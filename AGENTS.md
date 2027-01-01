# AGENTS.md — Adamantine Operational Guide

**Adamantine** (`v0.2.2`, `side = Client`, `ABI v1`) is a surgical **Rust + SIMD + C# (.NET 8 / C# 12)** performance accelerator for **tModLoader (Terraria 1.4.4)**.
It replaces only verified CPU, GC, and system hot paths while preserving 100% visual/gameplay parity and modpack compatibility (vanilla, Calamity, Fargo's Mutant & Souls 2.0, Spirit Reforged, CalValEX, Catalyst, Luminance, Lights, HEROsMod, MagicStorage, SummonersAssociation, Daybreak, HighFPSSupport).

> **Agent Fast-Start:** Read this file + [`docs/SCENARIO_MATRIX.md`](docs/SCENARIO_MATRIX.md) + [`docs/V2_PLAN.md`](docs/V2_PLAN.md) before touching code. Check the **Do-Not-Reattempt Registry** and **Hard-Won Invariants** below before writing any `ILHook`, `Hook`, or native change.

---

## 1. Core Principles (Non-Negotiable)

1. **Profiler-driven only**: Never optimize a subsystem without a `dotnet-trace` CPU/GC trace in `profiles/` or an in-game `/adamantine profile` capture proving it is a real bottleneck (see [`docs/PROFILING.md`](docs/PROFILING.md)).
2. **Coarse FFI Batching**: Never call Rust per-entity (projectile/dust/NPC/tile). Keep persistent state in opaque `EngineState` (`IntPtr`) and cross FFI at most **1–3 times per frame/tick** over pinned zero-copy buffers. If a kernel is memory-bound on managed arrays (like `Main.dust[]` or `SpatialGridSystem` L1 dirty-cell clear), run it directly in C# and keep the Rust export in ABI v1 for parity testing.
3. **Stability First (Zero Crashes, Zero Reload Leaks)**:
   - Every `extern "C"` function in `native/src/lib.rs` must validate null pointers, alignment, zero/negative/excessive dimensions, non-finite/subnormal floats, and byte-size overflow before constructing slices.
   - Never let a Rust panic unwind across FFI (`panic = "abort"` + defensive upfront checks).
   - Every C# detour/ILHook must fail closed and fall back cleanly to vanilla `orig(...)` on load/reflection failure, ABI mismatch, or unexpected game state.
   - `Adamantine.Unload()` MUST call `EngineHost.Shutdown()` (`adm_engine_destroy`) **before** `NativeBridge.Shutdown()` (`NativeLibrary.Free`).
   - All hooks, `[ThreadStatic]` caches, GPU resources, and mutated arrays/dictionaries/comparers MUST be restored cleanly on `Unload()` so tModLoader's collectible `AssemblyLoadContext` (ALC) unloads without leaking or crashing on *Reload Mods*.
4. **Numerical & Visual Parity Gate**:
   - Rust unit/parity tests (`native/tests/parity_and_abi.rs`): SIMD vs scalar oracle (`max_abs_err <= 1e-6`, `LightMap.Blur` bit-exact `0.000E+000`).
   - Real-CLR deterministic suite (`HeadlessTestSuite.cs`, 11/11 suites via `./scripts/verify.sh`): verifies parity, allocations, and real `tModLoader.dll` IL patches.
   - Real-GPU headless A/B (`./scripts/autotest-client.sh`) + in-game `ParityDebugMode` (`/adamantine parity on`).
5. **Live Master Toggle Parity**: Every optimization must respect `AdamantineConfig.MasterEnabled` (and its own `Enable*` flag if exposed) with zero reload; detours that detach external hooks MUST restore them in `SyncMasterState(false)` (called by both `SetMasterEnabled` and `AdamantineConfig.OnChanged`) and `Unload()`.
6. **Engineering-Only Repo (External Copy Control)**: This repository holds only engineering, code, reproducible benchmarks, and technical documentation. Do not create or independently rewrite promotional copy, social posts, commercial pitches, or marketing strategies. Public storefront copy (`mod/description_workshop.txt`, `mod/description.txt`, and the opening block of `README.md`) must follow the exact maintainer-approved copy (without adding em-dashes `—` or promotional adjectives).

---

## 2. Repository & Subsystem Map

### Top-Level Layout

| Path | Purpose |
| --- | --- |
| `native/` | Rust crate (`adamantine` v0.2.0): FFI boundary (`lib.rs`), `EngineState` (`state.rs`), AoSoA AVX2/SSE2 + ARM64 NEON (`vst3q_f32`/`vqtbl2q_u8`/`vmaxnmq_f32`) `light.rs`, `spatial.rs`, `dust.rs`, Criterion bench (`benches/light_blur.rs`), parity/ABI tests (`tests/parity_and_abi.rs`) |
| `mod/Adamantine.cs` | `Mod` entry: early ctor `Instance = this`, `NativeBridge.TryInit`, `EngineHost.Initialize`, `SustainedLowLatency` GC sync, strict teardown order in `Unload()` |
| `mod/Config/AdamantineConfig.cs` | Client-side `ModConfig` + cached static hot-path flags (`MasterEnabled`, `Fast*Enabled`, `BossAutoBoostEnabled`, `FastFnaBatchEnabled`, `FrameBudgetGovernorEnabled`, etc.); `SetMasterEnabled` + `OnChanged` cache/state sync |
| `mod/Core/` | 31 C# files implementing native FFI bridge, lighting/render/FNA/simulation/GC kernels, FrameBudgetGovernor, modpack compat patches, structured diagnostics, headless tests, and GPU autotest harness (table below) |
| `mod/Native/` | Bundled portable native libs: `libadamantine.so` (Linux x86-64), `adamantine.dll` (Windows x86-64), and `libadamantine.dylib` (macOS Universal2 arm64 NEON + x86-64) — runtime AVX2 dispatch + SSE2/NEON |
| `mod/Localization/` | `en-US_Mods.Adamantine.hjson` — ModConfig labels & tooltips |
| `scripts/` | Build, verification, graphics config, versioned benchmark registry (`bench-registry.sh` + `bench-analyze.py`), competitor benchmark runner (`bench-competitors.sh` + `bench-competitors-analyze.py`), and profiling/autotest automation (Section 6) |
| `tools/bench-harness/` | Standalone `ZBenchHarness` zero-optimization microscope mod (loaded last) enabling true `no-adamantine` baselines + untouched historical version benchmarking (`v0.1.0`..`current`) and rival comparisons across `normal` + `journey` |
| `benchmarks/` | Persistent versioned benchmark ledgers (`history.json`, `competitors.json`), keyed by `(Terraria+tML epoch, packMode)` |
| `docs/` | [`BENCHMARK_HISTORY.md`](docs/BENCHMARK_HISTORY.md), [`COMPETITOR_BENCHMARKS.md`](docs/COMPETITOR_BENCHMARKS.md), [`V2_PLAN.md`](docs/V2_PLAN.md), [`ARCHITECTURE.md`](docs/ARCHITECTURE.md), [`FFI_CONTRACT.md`](docs/FFI_CONTRACT.md), [`SCENARIO_MATRIX.md`](docs/SCENARIO_MATRIX.md), [`COMPATIBILITY.md`](docs/COMPATIBILITY.md), [`PROFILING.md`](docs/PROFILING.md), [`ROADMAP.md`](docs/ROADMAP.md), [`TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md) |

### `mod/Core/` Complete Subsystem Index (31 Files)

| Category | File | Responsibility & Key Hooks |
| --- | --- | --- |
| **Native Bridge & State** | `NativeBridge.cs` | `ABI v1` (`ExpectedAbiVersion = 1`), SHA-256 cached native extraction, `delegate* unmanaged[Cdecl]` loaders |
| | `EngineHost.cs` | `ReaderWriterLockSlim`-guarded `EngineState` lifecycle (`TryLightBlur`, `TrySpatialRebuild`, `ReconfigureWorkers`, `Shutdown`) |
| | `LightMapAccess.cs` | Reflection-once compiled getters + per-pass grid cache for `LightingEngine._activeLightMap`, `_colors`, `_mask`, `IsTilePitchBlack` |
| **Lighting & Scan Kernels** | `FastLightSystem.cs` | `On_LightMap.Blur` → Rust `adm_light_blur`, `ParityDebugMode`, fallback & µs telemetry |
| | `FastScanSystem.cs` | Phase #1 (`ExportToMiniMap`), Phase #2 (`SceneMetrics` + boss 15 Hz + `FargoGlobalTile`/`WorkshopDetection` fast dispatch), Phase #3 (`ExportTo` zero-alloc + surface/underground/hell/water zero-skip + dynamic `HEROsMod.LightHack` whitelist) |
| | `FastColorSliceSystem.cs` | `Lighting.GetColor4Slice`, `GetColor9Slice`, `GetCornerColors` + `*Direct` entrypoints (bit-exact) |
| **Tile / Wall / Liquid / BG Render** | `FastRenderBlackSystem.cs` | Static `DepthStencilState.Default` in-place `ILHook` on `RenderBlack`/`RenderWalls` + single-thread column-major P-core `DrawBlack` (`SunkenSeaBiome` delegated) |
| | `FastBlackSolidCullSystem.cs` | Zero-trampoline `TileDrawing.Draw` IL cull for 4-side-occluded pitch-black vanilla + safe modded solid tiles; 9 IL-verified whitelisted `GlobalTile` hooks (fail-safe to `On_TileDrawing.DrawSingleTile`) |
| | `FastSlicedTileSystem.cs` | Zero-trampoline `ILHook` in `TileDrawing.DrawBasicTile` replacing `DrawSingleTile_SlicedBlock` with direct `LightMap` reads + horizontal/vertical slice coalescing |
| | `FastBackgroundCullSystem.cs` | `Main.ShouldDrawBackgroundTileAt` + in-place `Main.DrawBackground` `ILHook` (Dirt/Fade/Cavern early culls, zero-alloc `Color[9]`, 2-row coalescing) |
| | `FastLiquidSystem.cs` | `LiquidRenderer.PrepareDraw` per-frame & cross-frame dedup + boss 6 Hz throttle + single-pass bit-exact dry-area fast-path, `SetWaveMaskData` 4-slot ring-buffer `SequenceEqual` diff, 0-added/0-removed `DrawNormalLiquids` operand swaps |
| | `FastAllocHooksSystem.cs` | In-place zero-alloc `ILHook`s (`WallDrawing.DrawWalls` black cull / `FullTileFast` / `DrawWallOutlinesFast` / `WallLoader` O(1) / `LoadWallFast`, `Sandstorm.EmitDust`, `LightingEngine`, etc.) |
| | `FastTilePaintSystem.cs` | Replaces `TilePaintSystemV2`'s 4 render dictionaries with Expression-compiled zero-boxing struct `IEqualityComparer<T>` (restored on `Unload()`) |
| | `FastFnaBatchSystem.cs` | `SpriteBatch.FlushBatch` IL skip for empty `Main.spriteBatch` flushes (never touches `TileBatch._spriteBatch` or custom effects) + zero-alloc `TileBatch` primary `VertexBuffer` read |
| **Entity / Simulation / UI / Audio** | `SpatialGridSystem.cs` | L1-resident dirty-cell clear (`_dirtyCells` + `_cellMarked`) 256-bit NPC bitset + `IL_Projectile.Damage` stack-local `SpatialCursor` (`tzcnt` iteration, `netOffset + 16px` pad, full custom-`Colliding` exclusion) |
| | `FastDustSystem.cs` | Single-pass Bresenham dust cap (preserves `customData != null` + 2048-bit type mask), `IL_Dust.NewDust` free-slot cursor, `On_Dust.NewDust` early-reject + inlined Fargo dust overrides, `PreUpdateGores`, zoom-aware `±128px` draw culls, `IsBossActive` + `HasActiveSavannaCloud` |
| | `FastPlotTileSystem.cs` | Zero-alloc `O(V)` queue + generation-stamped visited set for `Utils.PlotTileArea` |
| | `FastWeatherSystem.cs` | `Main.DrawRain` + `Rain.Update` pitch-black/off-screen culling & boss rain draw suppression |
| | `FastChatTextSystem.cs` | Plain-string fast-path across `ChatManager` `string` overloads + zero-Regex `ChatManager.ParseMessage` fast-path (plain & `[tag(/opts)?:text]`) + `DrawColorCodedStringShadow(TextSnippet[])` routing through patched `DrawColorCodedString(TextSnippet[])` (0% `Regex.Split`) |
| | `FastSoundSystem.cs` | `SoundPlayer.Play_Inner` early-exit for strictly inaudible calls (muted or `>3200px`, no loops/callbacks) |
| **System & Modpack Compat** | `PCoreAffinitySystem.cs` | Linux 3-tier (`Main=P`, `Workers=E`, excludes `LP-E`) + Windows hybrid P-core pinning + macOS XNU QoS (`USER_INTERACTIVE`); lock-guarded off-thread reclaim + clean `Unload()` restore |
| | `FrameBudgetGovernorSystem.cs` | Always-on 120f zero-alloc frametime ring buffer (`P50/P95/P99/Spikes`) + hysteresis L0/L1/L2 Dynamic Frame-Budget Governor (`PostDrawInterface`, zero overrides at Level 0) |
| | `SteamPresenceSystem.cs` | Periodic Steamworks `"connect"` (`+connect_lobby <id>`) & `"status"` RichPresence refresh |
| | `FastModCompatSystem.cs` | **~9,190 lines, 73 `TryPatch*` methods** (24 vanilla/tML in `Load()` incl. `ScreenShaderData.Apply` cached `"uImageSize{N}"`, `FancyClassic`/`HorizontalBars` `ResourceDrawSettings.TextureGetter` delegate cache, `MusicLoader.GetMusicSlot(Mod, string)` cache, `Main.CheckBossIndexes` zero-alloc, `Main.SortStardustDragonProjectiles` fast-skip, `ResourceOverlayLoader` concrete `List` + `in`-param indexed loops, `TriggersSet.Reset` zero-alloc, `WindGrid.ScanPlayer` zero-alloc, `Main.DrawInfoAccs` request cache, modded-item idle skip in `SyncLastVisualizedItem`; 49 third-party/content patches in `PostSetupContent()` incl. `FargoSoulsPlayer.ModifyScreenPosition` zero-alloc `CoffinPlayerSoul` loop, `SpiritReforged.PersistentNPCSystem.ActiveRegion` zero-alloc distance scan, zero-SyncProxy `TileDrawing.GetTileDrawData` inline for SpiritReforged+Daybreak, zero-SyncProxy `TileDrawing.DrawSingleTile` Part2 inline for `SpiritReforged.CustomContainerLoader`, `ExtraDrawOnPlayer.DrawPlayers` empty-dict guard, `BossChecklist.RecordModPlayer.RecordsForWorld` cached `Guid.ToString()`, `FlameFieldRenderer`, `ScarecrowSlot.DrawHat` off-screen cull, `TileMerger` texture cache + 8× constant `int[]` hoist, `BestiaryRespriteSystem` change-gate, `PotionBag.AnyCompletedPotions`, `RadiantPlayer.PreUpdate`, `TeamSpectate` UI layer cache) targeting `Fargowiltas`, `FargowiltasSouls` (`v2.0.0.17+`), `SpiritReforged`, `BossChecklist`, `Daybreak`, `TeamSpectate`, `CalValEX`, `HEROsMod`, `SummonersAssociation`, `PrismaAlchemy`, and vanilla/tML core hot loops (full index in [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)) |
| **UI, Diagnostics & Testing** | `AdamantineToggleUiSystem.cs` | Optional draggable `icon.png` HUD button for live ON/OFF A/B toggle |
| | `AdamantineDiagnosticsSystem.cs` | `/adamantine diagnose [frames|now]`: structured `schemaVersion=2` JSON (`adamantine-diagnose.json`), frametime percentiles, GC/FNA/Governor telemetry & automated conflict/health advisories |
| | `DiagnosticsCommand.cs` | `/adamantine` chat command (`status`, `top`, `diagnose`, `profile`, `bench`, `on|off|toggle`, `fna`, `governor`, `budget`, per-kernel toggles, `parity`) |
| | `InGameProfilerSystem.cs` | Zero-overhead-when-off live `Update`/`Draw` frame profiler (`/adamantine profile [frames]`) |
| | `ClientGpuBenchSystem.cs` | Live `/adamantine bench [frames]` CSV logger (`<SavePath>/adamantine-bench.csv`) + menu bench (`ADAMANTINE_BENCH_CLIENT=1`) |
| | `AutoTestHarnessSystem.cs` | Zero-overhead-unless-`ADAMANTINE_AUTOTEST` automated 46+ scenario real-GPU A/B & PNG parity harness (incl. 15s `--journey` continuous traversal suite with warmup pre-sweep & sustained bosses) |
| | `HeadlessTestSuite.cs` | 11 deterministic real-`tModLoader.dll` parity, allocation, lifecycle, and IL-patch verification suites |

---

## 3. Hard-Won Invariants & Pitfalls (Read Before Editing!)

### Lifecycle & Load-Order Rules
1. **`ModSystem.Load()` runs BEFORE `Mod.Load()`**:
   - `Adamantine()` constructor sets `Instance = this;` so `ModSystem.Load()` can log via `Adamantine.Instance?.Logger`.
   - `NativeBridge.TryInit` and `EngineHost.Initialize` run in `Adamantine.Load()`. Never call `EngineHost` inside `ModSystem.Load()`.
2. **Third-party mod patches MUST run in `PostSetupContent()`, NEVER in `Load()`**:
   - `Adamantine` loads alphabetically early (`A...`), before `CalamityMod`, `Fargowiltas*`, `MagicStorage`, `SpiritReforged`, `SummonersAssociation`, `Daybreak`, etc.
   - In `Load()`, other mods' `Load()`/`SetStaticDefaults()` have NOT run yet — their `ModTile`/`ModNPC` IDs, `TileLoader.HookSwitchTiles`, and static fields are still empty/uninitialized (caught in Rounds 11–12).
   - Rule: Vanilla/tML core hooks go in `Load()`; **every** third-party mod hook or `TileLoader`/`ProjectileLoader` content-table inspection goes in `PostSetupContent()` (and dynamic tile registries like `SpiritReforged` also re-scan in `OnWorldLoad()`).
3. **Collectible `AssemblyLoadContext` (ALC) & Teardown Hygiene**:
   - Every `[ThreadStatic]` static field that holds a mod-defined struct/class OR another mod's type (e.g., `SpaceCacheEntry[]`, `_reusableAtmosList`, `_reusableFargoNpcClosure`) MUST be nulled on the Main Thread via `Main.QueueMainThreadAction(...)` in `Unload()`, or tML cannot GC the unloaded mod ALC.
   - Unmanaged GPU objects (`DepthStencilState`, `Texture2D`) MUST be disposed on the Main Thread in `Unload()` (never leak `new DepthStencilState()` per frame).
   - Any in-place mutation of external arrays/dictionaries/comparers/detours (`TileLoader.HookPostDraw` slot, `TilePaintSystemV2` dictionaries, `HydrothermalVent._comparer`, detached `On_Dust.NewDust`/`On_Projectile.VanillaAI`/`On_NPC.VanillaAI_Inner` delegates) MUST be restored to its exact original state in `Unload()`.
4. **`IsBossActive` vs `BossAutoBoostEnabled` decoupling**:
   - `FastDustSystem.RefreshBossActive()` MUST stay decoupled from `AdamantineConfig.BossAutoBoostEnabled` (Round 9 bug fix). `IsBossActive` drives safe boss-combat throttles (`FastScanSystem` 15 Hz, `FastLiquidSystem` 6 Hz, `WorldGen.UpdateWorld_Inner` 15 Hz); `BossAutoBoostEnabled` (default `true`) controls `BossCosmeticDustCap` (`800`) and boss rain draw suppression.

### MonoMod `ILHook` & Reflection Rules
5. **`ILHook` `il.Body.Method` is ALWAYS static**:
   - MonoMod wraps instance methods in a static `DynamicMethodDefinition` where `HasThis == false` and `Parameters[0]` is `this`.
   - Always compute `int baseIdx = il.Body.Method.HasThis ? 0 : 1;` before indexing `il.Body.Method.Parameters[baseIdx + N]` (avoiding silent off-by-one `InvalidProgramException`, caught in `SpiritReforged.InstancedOffsetPlayer`).
6. **Never use `EmitDelegate` + `Remove()` in large `Main.*` methods**:
   - Mutate instructions in place with direct `OpCodes.Call` to static helpers (preserving branch targets and other mods' `ILHook`s like Calamity's `DrawWalls` / `DrawNormalLiquids`), and test the patch against real `tModLoader.dll` in `HeadlessTestSuite`.
7. **Watch out for `SyncProxy` overhead on tiny hot methods**:
   - Adding the *first* `ILHook` or `Hook` to a tiny per-tile / per-projectile method triggers MonoMod's `SyncProxy` + DMD trampoline overhead (`+0.8–1.4%` CPU). Prefer direct hook-array slot replacement (like `VanillaMergeTile.PostDraw`), lazy detour gating (`PhantasmalBolt2` / `GolemHead`), or inlining inside an already-hooked hot site (`FastDustSystem.OnDustNewDust`).
8. **Always pass explicit `Type[]` to `Type.GetMethod(...)`**:
   - Avoids `AmbiguousMatchException` on overloaded methods (`ModTile.NearbyEffects`, `ModWall.ModifyLight`, `ModProjectile.Colliding`, `InstancedOffsetPlayer.InstanceOffset`).
9. **Always verify `MethodInfo.ReturnType` in IL early-exits**:
   - Confirm exact return type (`bool` → `Ldc_I4_0`, `Vector2` → `Ldloc`/`Initobj`) and branch opcode (`Brtrue` vs `Brtrue_S` for jumps >127 bytes).
10. **Never assume `HashSet<T>` implements `ICollection`**:
    - `HashSet<T>` implements `ICollection<T>` and `IEnumerable`, NOT non-generic `System.Collections.ICollection` (caught in Round 5 `SpiritReforged.UISystem`).
11. **Check `Daybreak` / post-load hook ordering**:
    - Mods alphabetically after `Adamantine` (like `Daybreak`) may add `ILHook`s after `Adamantine.Load()`. When routing through a patched method (`ChatManager.DrawColorCodedString(TextSnippet[])`), ensure callers (`DrawColorCodedStringShadow`) aren't bound to an older JIT-inlined copy.
12. **Never hardcode Roslyn compiler-generated ordinals**:
    - Never hardcode `<>c__DisplayClass66_0` or `<0>__MethodName` in `GetNestedType`/`GetField` — minor third-party mod updates (`FargowiltasSouls v2.0.0.15 → v2.0.0.17`) shift those ordinals (`66_0 → 68_0`, `<0>__ → <1>__`). Always match dynamically by prefix (`<>c__DisplayClass`) or suffix (`__MethodName`) + delegate type.
13. **Never skip `PrepRenderState()` on `TileBatch._spriteBatch`**:
    - `Terraria.Graphics.TileBatch.Begin(7)` deliberately calls `this._spriteBatch.Begin(...); this._spriteBatch.End();` with `0` sprites on its private `_spriteBatch` to bind vertex buffers and apply `spriteEffectPass`. `FastFnaBatchSystem` MUST only skip empty flushes when `ReferenceEquals(sb, Main.spriteBatch) && customEffect is null`.
14. **Use `vmaxnmq_f32` (not `vmaxq_f32`) in ARM64 NEON**:
    - `vmaxnmq_f32` implements IEEE-754 `maxNum` matching `f32::max` for bit-exact `0.000E+000` parity in `native/src/light.rs`.

### Profiling & Testing Pitfalls
13. **Valid `dotnet-trace` profile names**:
    - `--trace-profile cpu-sampling` is **INVALID** in `dotnet-trace collect` (fails silently with no `.nettrace`). Use `--trace` (default profile) for CPU sampling, and `--trace --trace-profile gc-verbose` for GC allocation traces.
14. **NixOS `dotnet-trace` OpenSSL `SIGABRT` (`CryptoNative_EnsureOpenSslInitialized`)**:
    - `~/.dotnet/tools/dotnet-trace` uses the Nix ELF interpreter (`/nix/store/...-glibc-.../ld-linux-x86-64.so.2`), so `nix-ld` does NOT intercept it. Pointing `DOTNET_ROOT` at Steam/tModLoader's bundled `.NET 8.0.0` without `LD_LIBRARY_PATH` causes `dlopen("libssl.so.3")` to fail and `abort()` during `--format Speedscope` conversion (leaving a coredump).
    - **Always** run `dotnet-trace` with the system/Nix `.NET` SDK (`DOTNET_ROOT="$(dirname "$(readlink -f "$(command -v dotnet)")")"`), or fallback to `LD_LIBRARY_PATH="/run/current-system/sw/share/nix-ld/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"` if using tML's runtime. Both `scripts/autotest-client.sh` and `scripts/profile-tml.sh` now handle this automatically.
15. **Live log location on Linux Steam**:
    - Always inspect `~/.local/share/Steam/steamapps/common/tModLoader/tModLoader-Logs/client.log` (NOT `~/.local/share/Terraria/tModLoader/Logs/`).
    - Always verify the running tModLoader PID start time against the latest build timestamp before attributing screenshots/CSV rows to a change.
16. **Headless Steam Policy (No Desktop Steam Windows)**:
    - Automated scripts MUST isolate from the Steam GUI by passing `-nosteam` (client runs) or `-server` (builds / headless server).
    - Whenever an operation genuinely requires the Steam API or Workshop, wrap it with `steam-headless --exec -- <cmd>` (or `./scripts/with-headless-steam.sh -- <cmd>`, which uses `steam-headless` when on `PATH` and falls back to temporary `steam -silent -nochatui -nofriendsui -cef-disable-gpu`) — never open the full Steam GUI.

---

## 4. Do-Not-Reattempt Registry (Measured Regressions / Rejected Ideas)

| Rejected Idea | Measured Result / Reason | Phase |
| --- | --- | --- |
| Hooking `Lighting.GetColor(int, int)` | **`0.20–0.37×` regression** (`0.74 → 1.99 ms`) — .NET 8 JIT devirtualizes vanilla `GetColor` | 3.6 |
| `Collision` swept-bbox air/dry pre-scans (`LavaCollision`, `SwitchTiles`, `TileCollision`, `SlopeCollision`) | **`+0.30–0.48 ms` regression** (`worm_boss_cluster 16.52 → 17.00 ms`) due to double scanning near floors | 3.20 R8 |
| `MagicStorage.Edits.SolidTopCollisionHackILEdits` `ILHook` | **`+0.27 ms` regression** from breaking JIT inlining (and `units=0` if run in `Load()`) | 3.20 R11 |
| Lone `ILHook` on `SpiritReforged.VanillaMergeTile.PostDraw` | **`1.37%` excl. CPU `SyncProxy` overhead** (replaced with direct `TileLoader.HookPostDraw` array slot swap → `0%`) | 3.18 / 3.19 |
| Lone `ILHook` on `FargowiltasSouls.PhantasmalBolt2.VanillaAI_Detour` | **`0.81% → 1.75%` excl. CPU regression** (replaced with lazy Moon Lord detour gating) | 3.18 / 3.20 R9 |
| `ILHook` on `Terraria.TimeLogger.DetailedDrawTime` / `DetailedDrawReset` | **`+0.056–0.079 ms` `D:other` regression** — tiny 7/23-instr static methods lose .NET 8 JIT inlining across ~30 `Main.DoDraw` callsites + `SyncProxy` overhead (`dotnet-trace` weight was vDSO sampling bias) | v2.0 R16 |
| `FasterAssetLoading` (from Not Quite Nitrate) | Load-time only (0 in-game FPS gain) + modded asset pipeline risk | 3.5 |
| Removing `wide = "0.7"` from `native/Cargo.toml` | Breaks non-AVX2 CPU portable fallback (`SIGILL` risk) | 3.9 |
| Installing *Not Quite Nitrate* alongside Adamantine | Redundant hooks on `GetColor4/9Slice`, `GetCornerColors`, `PlotTileArea`, `DrawBlack` | 3.5 |

---

## 5. ABI Versioning Rule

- `ADM_ABI_VERSION` (`1`) is defined in `native/src/lib.rs` and mirrored in `mod/Core/NativeBridge.cs` (`ExpectedAbiVersion`).
- Any breaking change to an `extern "C"` signature or `#[repr(C)]` struct MUST bump both constants together and update [`docs/FFI_CONTRACT.md`](docs/FFI_CONTRACT.md).
- Pure-C# optimizations do **not** bump `ADM_ABI_VERSION`.

---

## 6. Authoritative Commands

```bash
# 1. FULL VERIFICATION GATE (Rust 5/5 tests, clippy/check -D warnings, portable .so + Adamantine.tmod, 11/11 real-CLR headless suites)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh

# 2. Build native portable .so + atomically install Adamantine.tmod (safe even if tML is open)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/build-mod.sh

# 3. Cross-compile portable Windows x86-64 adamantine.dll (requires cargo-zigbuild or mingw-w64)
./scripts/build-windows.sh

# 4. Real-GPU headless A/B suite (requires gamescope; close tML first or pass --force)
./scripts/autotest-client.sh --quick                                        # 5 vanilla scenarios
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 150 --warmup 30  # 28-mod biome+boss A/B
./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 120 --warmup 30 --pass-mode adm --trace --trace-profile gc-verbose

# 4b. Versioned Historical Benchmark Registry (true no-Adamantine baseline + v0.1.0..current, normal + journey)
./scripts/bench-registry.sh --all                         # Full matrix -> benchmarks/history.json + docs/BENCHMARK_HISTORY.md
./scripts/bench-registry.sh --baseline-only               # Refresh pure no-Adamantine baseline after a Terraria/tML update
./scripts/bench-registry.sh --targets no-adamantine,v2.0-dev

# 4c. Head-to-Head Workshop Competitor Benchmarks (vanilla + 28-modpack, normal + journey)
./scripts/bench-competitors.sh --pack both                # Full matrix -> benchmarks/competitors.json + docs/COMPETITOR_BENCHMARKS.md

# 5. Rust tests & Criterion microbenchmarks
cargo test --manifest-path native/Cargo.toml
RUSTFLAGS="-C target-cpu=native" cargo bench --manifest-path native/Cargo.toml --bench light_blur

# 6. Graphics/GC launcher profile (reversible anytime)
./scripts/configure-graphics.sh opengl   # Recommended (mesa_glthread + GCConserveMemory=1 + GCRetainVM=0)
./scripts/configure-graphics.sh vanilla  # Untouched tModLoader default

# 7. Manual Speedscope capture of a live tModLoader process (45s)
./scripts/profile-tml.sh boss-capture 45
```

---

## 7. Definition of Done for Any Change

- [ ] `RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh` passes cleanly:
  - `5/5` Rust tests (`parity_and_abi.rs` + crate tests) PASS.
  - `cargo clippy` / `cargo check --all-targets -D warnings` clean (`0` warnings).
  - C# Roslyn build produces `0 errors, 0 warnings` and packages `Adamantine.tmod`.
  - `11/11` real-`tModLoader.dll` headless suites PASS (add assertions to `HeadlessTestSuite.cs` for any new ILHook/invariant).
- [ ] If native Rust code changed: verify `mod/Native/libadamantine.so` rebuilt (and `mod/Native/adamantine.dll` via `./scripts/build-windows.sh` before release).
- [ ] If hot-path behavior changed: run `./scripts/autotest-client.sh` (A/B) and inspect `run.log` for zero Adamantine warnings/exceptions and verified speedup/alloc improvement.
- [ ] Update affected docs (`docs/ROADMAP.md`, `docs/SCENARIO_MATRIX.md`, `docs/COMPATIBILITY.md`, `docs/PROFILING.md`, `docs/ARCHITECTURE.md`, `docs/FFI_CONTRACT.md`) in the same change.
- [ ] **Release sync:** Whenever publishing a new version to Steam Workshop, always commit, tag (`vX.Y.Z`), and push `main` + tag to GitHub together.

# Modpack Compatibility & Safety Guarantees

Based on the active modpack (`~/.local/share/Terraria/tModLoader/LastLaunchedMods.txt`), Adamantine is explicitly designed around these high-interaction mods:

| Mod | Interaction Surface | Adamantine Safety Rule |
| --- | --- | --- |
| **CalamityMod** | Heavy custom projectiles, telegraph dust, custom lighting, `FancyTileMergeGlobalTile.PostDraw`, `SpecialLiquidDrawingSystem`, `MultiVariantWallDrawingSystem` | Never hook per-projectile; dust culling maintains an explicit protected-type bitset; all kernels default-safe and toggleable. `FastBlackSolidCullSystem` culls strictly pitch-black (`RGB == 0`), 4-side-occluded solid opaque vanilla tiles plus safe modded opaque terrain tiles (`IsSafeModTileTypeForBlackCull`: rejects custom interfaces such as Calamity `IGlowMaskTile`, draw/light overrides `PreDraw`/`PostDraw`/`SpecialDraw`/`DrawEffects`/`EmitParticles`/`ModifyLight`, and `*Glow*` members), preserving Calamity glowmasks and edge silhouettes, and explicitly whitelists `CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile::PostDraw` so the zero-trampoline `TileDrawing.Draw` IL cull stays active; unknown `GlobalTile.PostDraw` hooks safely fall back to `On_TileDrawing.DrawSingleTile`. `FastSlicedTileSystem` replaces `TileDrawing.DrawSingleTile_SlicedBlock` (0 hooks across the modpack). `FastLiquidSystem` deduplicates identical back-to-back `LiquidRenderer.PrepareDraw` calls and performs strictly 0-added/0-removed in-place Operand swaps inside `DrawNormalLiquids` (compatible with `SpecialLiquidDrawingSystem`). `FastAllocHooksSystem`'s `WallDrawing.DrawWalls` patches stay completely disjoint from `MultiVariantWallDrawingSystem` (`IL_02a2..IL_0317`) and cull modded pitch-black walls only when `!_wallHasPreDraw[w]`. `FastScanSystem`'s water-aware zero-light skip inspects `IWaterStyleModifyLight` so Sulphurous/Sunken Sea open water still runs `ModifyEmit`. |
| **Lights (Lights and Shadows)** | Post-processing / lighting shaders | Hooks `On_LightMap.Blur` cleanly via MonoMod so `Lights`'s hooks still run; if `Lights` alters `LightMap` invariants, `ParityDebugMode` flags it and fallback calls `orig(self)`. |
| **Luminance** | Shader pipeline & rendering hooks | Adamantine does **not** touch `SpriteBatch` or shader state. |
| **HighFPSSupport** | Sub-frame interpolation & frame pacing | Adamantine runs purely inside `LightMap.Blur` (which `HighFPSSupport` invokes normally) and uses a bounded worker pool so frame pacing is never starved. |
| **CatalystMod** | Hooks `Gore::NewGore` & `NPC::UpdateNPC` | `FastDustSystem` only deactivates far off-screen `Gore` in `PreUpdateGores`; never hooks `NewGore` or `UpdateNPC`. |
| **Fargowiltas** | High NPC/projectile counts; hooks `SceneMetrics::ExportTileCountsToMain()` & `FargoGlobalTile.NearbyEffects` | `NpcSpatialGrid` supports all `Main.maxNPCs = 200` slots cleanly in `4 × u64` bitsets. `FastScanSystem` accelerates `ScanAndExportToMain` while calling `ExportTileCountsToMain()` identically, dispatches `FargoGlobalTile.NearbyEffects` only for station tiles `{125, 287, 354, 377, 464}` (plus `TileID.Sets.Torch` when `closer=true`), and throttles it (`SceneMetricsInterval = 4`, range `1..16`, adaptive `<= 12` when `> 3 ms`, instant refresh on `>= 12` tile move / world / ore-finder). |
| **HEROsMod** | `LightHackGlobalWall.ModifyLight` (global fullbright toggle) | `FastScanSystem` whitelists `HEROsMod.HEROsModServices.LightHackGlobalWall` and dynamically reads `LightHack.LightStrength` once per frame: zero-light scan skip stays active whenever `LightStrength <= 0`, and disables automatically the instant LightHack is turned on. Any unknown `GlobalWall.ModifyLight` still disables zero-light skip unconditionally. |
| **MagicStorage / SerousCommonLib** | Custom `SceneMetrics` pylon scans + `NearbyEffects` blocking hooks | `FastScanSystem.OnScanMetrics` delegates immediately to `orig` when `!ReferenceEquals(self, Main.SceneMetrics)`, preserving custom `SceneMetrics` scans and `DoBlockHooks` untouched. |
| **UnCalamityModMusic** | `WorkshopDetection.NearbyEffects` clears `tileCenters` on `closer=false` | `FastScanSystem.TryRunFastScanMetrics` calls `WorkshopDetection` once after the biome loop (when any active tile was seen) instead of ~15,000 redundant `Clear()` calls; `closer=true` stays per-tile exact. |
| **LifeSourcesLight** | Injects light sources into `LightMap` | Runs *before* `LightMap.Blur`; Adamantine operates on whatever `_colors` values are already populated. |
| **Not Quite Nitrate** *(superseded)* | `GetColor4Slice/9Slice`, `GetCornerColors`, `PlotTileArea`, `DrawBlack` | Adamantine now includes clean, toggleable, bit-exact equivalents (`FastColorSliceSystem`, `FastPlotTileSystem`, `FastRenderBlackSystem`, plus zero-alloc `TileLightScanner.ExportTo` and `Main.RenderWalls`). Do **not** install both simultaneously to avoid redundant hooks. `FastRenderBlackSystem` detects `CalamityMod.SunkenSeaBiome` and delegates to `orig` inside Sunken Sea (when `Main.BackgroundEnabled`) so Calamity's `ChangeBlackThreshold` ILHook is preserved 100%. `FastScanSystem.ExportTo` only skips `GetTileLight` when IL-proven bit-exact (dry non-emissive tiles; `CalamityMod`'s `SpecialLiquidDrawingSystem::ModifyEmit` exits immediately when `HasTile \|\| LiquidAmount <= 0`), dynamically whitelists `HEROsMod.LightHackGlobalWall` (`LightStrength <= 0`), and auto-disables the skip if any unknown `GlobalWall.ModifyLight` is present. |

## Multiplayer & Co-op (`side = Client`)

Adamantine declares `side = Client` in `mod/build.txt`:
- **Only your machine needs `Adamantine.tmod`.**
- You can **Host & Play** or **join any friend's server** without requiring friends (including Windows players) to install Adamantine, and tModLoader keeps it loaded in `Client Side mods`.
- `FastLightSystem` and `FastDustSystem` are 100% client-side visual/CPU accelerations and never alter network packets or gameplay state.
- `SpatialGridSystem` is kept `EnableSpatialGrid = false` by default because Calamity/modded laser and whip projectiles override `ModProjectile.Colliding` with custom ray hitboxes larger than `proj.Hitbox`; never filter `Projectile.Damage` blindly by `proj.Hitbox`.

## Sharing `Adamantine.tmod` with Friends

You can copy `Adamantine.tmod` into a friend's `Terraria/tModLoader/Mods/` folder — behavior depends on OS and CPU:
- **Linux (`x86_64`)**: All C# and Rust kernels run. Build with `./scripts/build-native.sh --portable` (`-C target-cpu=x86-64`) before sharing: `native/src/light.rs` uses runtime `is_x86_feature_detected!("avx2")` dispatch so modern CPUs still get full AVX2 speed while older CPUs safely fall back to `wide` SSE2 (no `SIGILL`).
- **Windows (`adamantine.dll`) / macOS (`libadamantine.dylib`)**: Locally built `.tmod` files bundle Linux `libadamantine.so`; use `scripts/build-windows.sh` (with `cargo-zigbuild`/`mingw-w64`) or `.github/workflows/build.yml` to produce portable `adamantine.dll` with runtime AVX2 dispatch. When absent on Windows/macOS, `NativeBridge.TryInit` cleanly falls back to vanilla C# for `LightMap.Blur` without crashing, while **all pure-C# kernels** (`FastColorSlice`, `FastCornerColors`, `FastPlotTile`, `FastRenderBlack`, `FastRenderWalls`, `FastLightScan`, `FastBlackSolidCull`, `FastBackgroundCull`, `FastDustSystem`, `SteamPresenceSystem`) still work normally.
- **Note**: `PCoreAffinitySystem` is Linux-only and cleanly skips on Windows/macOS (`Non-Linux (skipped)`).

## Graphics API Guidance (Linux / Intel Meteor Lake)

Adamantine is **100% CPU-side** and works identically under OpenGL, Vulkan, and DirectX.
In-world testing on `Intel Core Ultra 5 125U` + `Intel Meteor Lake-P [Intel Graphics]` (`Mesa 26.3.1`) with `Lights` (Lights And Shadows):
- **Recommended**: **OpenGL + `mesa_glthread=true` + `DOTNET_GCConserveMemory=1`** (`./scripts/configure-graphics.sh opengl`).
  - Verified in-world via `/adamantine bench 300` (`1920×1200`, `Lights=True`, Forest night): OpenGL hit **`61 FPS (100%)`** (`VmRSS = 1,885 MB`, `Render #0 = 5.10 / 8.31 ms`), whereas FNA3D Vulkan + Mailbox hit `40.5 FPS` cold / `49.8 FPS` warm (`VmRSS = 2,871 MB`, **`+986 MB` RAM**, `Render #0 = 7.99 / 26.95 ms`, and 5× `RGBA8 swapchain unsupported` fallbacks).

## Automatic Fallback Rules

`FastLightSystem` automatically falls back to vanilla `orig(self)` without logging spam if ANY of the following holds:
1. `AdamantineConfig.EnableFastLight == false`
2. Native library failed to load or failed ABI handshake (`NativeBridge.IsReady == false`)
3. Private field accessors (`_colors`, `_mask`) fail to bind on a future tModLoader update
4. `map.Width <= 0 || map.Height <= 0` or array lengths don't match `Width * Height`
5. Native call returns a non-zero status code (`!= ADM_OK`)
6. After `MaxConsecutiveErrors` (3) native errors, the kernel auto-disables itself for the session and notifies the player in chat.

# Modpack Compatibility & Safety Guarantees

Based on the active modpack (`~/.local/share/Terraria/tModLoader/LastLaunchedMods.txt`), Adamantine is explicitly designed around these high-interaction mods:

| Mod | Interaction Surface | Adamantine Safety Rule |
| --- | --- | --- |
| **CalamityMod** | Heavy custom projectiles, telegraph dust, custom lighting | Never hook per-projectile; dust culling maintains an explicit protected-type bitset; all kernels default-safe and toggleable. |
| **Lights (Lights and Shadows)** | Post-processing / lighting shaders | Hooks `On_LightMap.Blur` cleanly via MonoMod so `Lights`'s hooks still run; if `Lights` alters `LightMap` invariants, `ParityDebugMode` flags it and fallback calls `orig(self)`. |
| **Luminance** | Shader pipeline & rendering hooks | Adamantine does **not** touch `SpriteBatch` or shader state. |
| **HighFPSSupport** | Sub-frame interpolation & frame pacing | Adamantine runs purely inside `LightMap.Blur` (which `HighFPSSupport` invokes normally) and uses a bounded worker pool so frame pacing is never starved. |
| **Fargowiltas** | High NPC/projectile counts | `NpcSpatialGrid` supports all `Main.maxNPCs = 200` slots cleanly in `4 × u64` bitsets. |
| **LifeSourcesLight** | Injects light sources into `LightMap` | Runs *before* `LightMap.Blur`; Adamantine operates on whatever `_colors` values are already populated. |

## Multiplayer & Co-op (`side = Client`)

Adamantine declares `side = Client` in `mod/build.txt`:
- **Only your machine needs `Adamantine.tmod`.**
- You can **Host & Play** or **join any friend's server** without requiring friends (including Windows players) to install Adamantine, and tModLoader keeps it loaded in `Client Side mods`.
- `FastLightSystem` and `FastDustSystem` are 100% client-side visual/CPU accelerations and never alter network packets or gameplay state.
- `SpatialGridSystem` is kept `EnableSpatialGrid = false` by default because Calamity/modded laser and whip projectiles override `ModProjectile.Colliding` with custom ray hitboxes larger than `proj.Hitbox`; never filter `Projectile.Damage` blindly by `proj.Hitbox`.

## Graphics API Guidance (Linux / Intel Meteor Lake)

Adamantine is **100% CPU-side** and works identically under OpenGL, Vulkan, and DirectX.
In-world testing on `Intel Core Ultra 5 125U` + `Intel Meteor Lake-P [Intel Graphics]` (`Mesa 26.3.1`) with `Lights` (Lights And Shadows):
- **Recommended**: **OpenGL (Mesa Iris — FNA default)** (`./scripts/configure-graphics.sh opengl`).
  - Under FNA3D Vulkan + `Lights` in-world, multi-pass `RenderTarget2D` synchronization (`Render #0–#3`) regressed to ~41 ms/frame (~16–23 FPS). OpenGL avoids this FNA3D Vulkan render-target bottleneck.

## Automatic Fallback Rules

`FastLightSystem` automatically falls back to vanilla `orig(self)` without logging spam if ANY of the following holds:
1. `AdamantineConfig.EnableFastLight == false`
2. Native library failed to load or failed ABI handshake (`NativeBridge.IsReady == false`)
3. Private field accessors (`_colors`, `_mask`) fail to bind on a future tModLoader update
4. `map.Width <= 0 || map.Height <= 0` or array lengths don't match `Width * Height`
5. Native call returns a non-zero status code (`!= ADM_OK`)
6. After `MaxConsecutiveErrors` (3) native errors, the kernel auto-disables itself for the session and notifies the player in chat.

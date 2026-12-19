# Architecture — Adamantine (.NET 8 ↔ Rust FFI)

## 1. The Golden Rule: Coarse FFI Batching

The single factor determining whether a C# ↔ Rust bridge wins or loses performance is **boundary crossing cost**:

- **Anti-pattern (per-entity FFI)**: Calling Rust 1,000× per tick (e.g. once per projectile or particle). P/Invoke transition + array pinning overhead destroys any SIMD gain.
- **Adamantine pattern (per-frame batching)**:
  1. Allocate a persistent `EngineState` in Rust once on `Mod.Load()`, held as an opaque `IntPtr` in `EngineHost`.
  2. Reuse pre-allocated Rust scratch buffers across frames (**zero per-frame heap allocations** in both .NET GC and Rust).
  3. Cross the FFI boundary **1–3 times per frame/tick**:
     - `adm_light_blur`: 1 call per lighting update over pinned `_colors` and `_mask`.
     - `adm_spatial_rebuild`: 1 call per tick over a contiguous `NpcBounds[200]` buffer (~3.2 KB); C# reads the shared bitset inline inside `Projectile.Damage`.
     - `adm_dust_cull_batch`: 1 call per tick for batch spatial culling of cosmetic dust.

## 2. Kernel 1: AoSoA SIMD LightMap Blur (`native/src/light.rs`)

### Why AoSoA (Strip-Major) Instead of Plain SoA?

In Terraria's `LightMap`, `_colors` is `Vector3[]` in column-major order (`index = x * height + y`).
Adamantine repacks `_colors` and the decay LUT into **contiguous 8-lane strips** (`[strip][step][8 lanes]`):

- **Zero `unsafe` in parallel loops**: `par_chunks_mut(steps * 8)` hands each 8-column (or 8-row) strip to a Rayon worker with compile-time disjointness guarantees.
- **L1 cache locality & zero false sharing**: One strip of 8 columns × 120 tiles = `8 * 120 * 4 B = 3.84 KB` per channel — fits entirely in L1d cache during both forward and backward passes.
- **Portable SIMD (`core::arch::x86_64` AVX2 + `wide::f32x8` fallback)**: Uses explicit AVX2 8×8 float transposes (24 ops), SSE2 8×8 byte transposes for the 1-byte packed `LightMaskMode` strip (12× less decay memory than 3× `f32` decay buffers), `vpermps` in-register decay LUT lookups, fused R+G+B recurrence (3× ILP), and branchless `vandnps` zero-cutoff.
- **Adaptive single-thread fast path & optional Rayon pool**: Grids `<= 40,000` tiles (`160×100`, `240×140`) execute single-threaded on the pinned P-core with zero Rayon fork-join barriers (measured faster than 2–4 threads). `EngineState` spawns an `Option<ThreadPool>` only when `worker_threads > 1` (default `1` = zero background threads).

### Exact Pass Order & Decay Semantics

Terraria's `LightMap.Blur()` performs `BlurPassCount` passes (typically 2, configurable per frame). Each pass performs:
1. Vertical forward + backward propagation along `y` (`0..height`, `height-1..=0`).
2. Horizontal forward + backward propagation along `x` (`0..width`, `width-1..=0`).
(Note: during Phase 2 parity validation against `ilspycmd` decompilation of `tModLoader.dll`, verify exact pass order, cutoff threshold `0.0185f` if applicable, and `LightMaskMode.Water` behavior; `adm_light_blur` supports `passes` and `cutoff` explicitly in its ABI so C# and Rust stay 100% aligned.)

## 3. Kernel 2: Spatial Hash Bitset (`native/src/spatial.rs`)

Terraria supports up to `Main.maxNPCs = 200` active NPCs.
200 bits fit in **4 × `u64` (32 bytes)** per grid cell:
- On each tick, C# packs active NPC AABBs into a reusable `NpcBounds[200]` array (~3.2 KB) and calls `adm_spatial_rebuild` once.
- Rust clears only touched cells (or the active grid window) and sets bit `npc_index` in every grid cell overlapped by that NPC's AABB.
- During `Projectile.Damage`, C# queries the shared `u64[cells * 4]` bitset buffer **directly in C# without crossing FFI**, iterating only set bits via `BitOperations.TrailingZeroCount`.

## 4. Kernel 3: Zero-Copy Inline Dust Culling (`mod/Core/FastDustSystem.cs` + `native/src/dust.rs`)

Because checking 4 camera bounds + a bitset per dust particle is memory-bound on `Main.dust[]`, the live mod runs a single-pass, zero-copy inline loop directly in C# (avoiding struct copies, locks, pinning, and a second pass per tick) with a 2048-bit protected dust-type bitset and automatic `customData != null` preservation. The Rust batch kernel (`adm_dust_cull_batch`) remains exported in ABI v1 for headless parity testing and future heavy filtering.

## 5. Lifecycle & Reload Safety

tModLoader isolates each mod in a collectible `AssemblyLoadContext` and reloads mods frequently in-process.
Strict teardown order in `Adamantine.Unload()`:

```
1. FastLightSystem.Unload()  -> Detach detours (wait for any in-flight call via ReaderWriterLockSlim)
2. EngineHost.Shutdown()     -> Acquire write lock -> adm_engine_destroy(_engine) -> _engine = IntPtr.Zero
3. NativeBridge.Shutdown()   -> NativeLibrary.Free(_libHandle) -> _libHandle = IntPtr.Zero
```

Violating this order (freeing the `.so`/`.dll` while `EngineState` or a Rayon worker thread is alive) causes a guaranteed segfault on mod reload. `EngineHost` enforces this invariant centrally.

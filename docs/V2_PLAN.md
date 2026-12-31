# Adamantine v2.0 — Architecture, Observability & Execution Plan

> **Agent Fast-Start:** Read [`AGENTS.md`](../AGENTS.md) + this file before implementing any v2.0 pillar. Every optimization in this plan is **profiler-driven**, **IL-verified**, **live-toggleable (`MasterEnabled`)**, **ALC reload-safe (`Unload()`)**, and subject to a strict **keep-or-reject A/B gate** (`./scripts/verify.sh` + `./scripts/autotest-client.sh`).

---

## 1. Verified `v0.1.6` Baseline & Remaining Bottlenecks

Evidence sources (all captured on real GPU `1920×1200`, 28-modpack + real save `Unhurting_Salt`):
- `profiles/autotest-20261230-132832/report.csv` (28-modpack A/B, `8/8 gc=0/0/0`, `411 → 0` spikes)
- `profiles/autotest-20261230-132630/report.csv` (`Unhurting_Salt` real world: `custom_spot 39.3 → 116.1 FPS`, `cave_dark 40.9 → 67.9 FPS`)
- `profiles/autotest-20261228-212024/worm-cpu.speedscope.json` (`worm_boss_cluster`: `107` NPCs, `412` projectiles)
- `profiles/autotest-20261229-215323/custom-spot.speedscope.json` (`Unhurting_Salt` `custom_spot`)
- Direct IL inspection of `FNA.dll`, `tModLoader.dll`, `FargowiltasSouls.dll`, and `SpiritReforged.dll`.

### Where Frame Time Still Goes in `v0.1.6`

| Remaining Hotspot | Measured Share / Metric | Root Cause (IL-Verified) | Target Pillar |
| --- | --- | --- | --- |
| **FNA Empty `SpriteBatch` Flushes (`Effect.INTERNAL_applyEffect` + `PrepRenderState`)** | `5.47–5.77%` self CPU (`Effect.Apply`) + `8.9–9.6%` incl (`FlushBatch`) | In `FNA.dll`, `SpriteBatch.FlushBatch()` calls `PrepRenderState()` (4 GPU state sets, `SetVertexBuffer`, `Indices`, 16 matrix float writes, `spriteEffectPass.Apply()` → `FNA3D_ApplyEffect`) **before** `if (numSprites == 0) return;`! | **Pillar 2** (`FastFnaBatchSystem`) |
| **`TileBatch` `GetVertexBuffers()` Per-Flush Allocation** | Called every `TileBatch.DrawBatch()` & `SortedDrawBatch()` | `GraphicsDevice.GetVertexBuffers()` allocates `new VertexBufferBinding[vertexBufferCount]` + `Array.Copy` on every call just to read `[0].VertexBuffer`. | **Pillar 2** (`FastFnaBatchSystem`) |
| **Idle Mod Renderers Scanning `Main.projectile[]` via LINQ** | 2× LINQ alloc + `2,002` iterations/frame even with 0 boss present | `FargowiltasSouls.FlameFieldRenderer.PrepareTarget` & `DrawProjectiles` allocate `Main.projectile.Where(...).Any()` + call `ModContent.ProjectileType<AbomDeathray>()` per active projectile every frame. | **Pillar 2** (`FastModCompatSystem`) |
| **ARM64 (Apple Silicon) Scalar Transpose & Unpack in `light.rs`** | Uses `wide::f32x8` + scalar `transpose_8x8_f32` / `unpack_h_to_col_strip_scalar` | `native/src/light.rs` only had hand-tuned SIMD intrinsics for `x86_64` AVX2/SSE2; `aarch64` fell back to scalar 8×8 transposes and AoS3 unpack. | **Pillar 1** (`native/src/light.rs` NEON) |
| **Extreme Combat Spikes Under Thermal/Power-Saver Load** | `worm_boss_cluster`: `14.96 ms` (`61.3 FPS`) balanced / `15.13 ms` (`60.6 FPS`) power-saver | Static intervals (`MiniMap`, `Metrics`, `Liquid`, `CosmeticDustCap`, `Rain`) cannot smoothly shed optional work when a sudden boss spike pushes frames past 15–16 ms. | **Pillar 3** (`FrameBudgetGovernorSystem`) |
| **Observability Gap for Workshop Users & Agents** | `/adamantine status` prints counters, but no single structured report | Users/agents had no 1-command structured snapshot (frametime P50/P95/P99, GC/alloc, FNA skips, active modpack census, conflict detector, machine-readable JSON). | **Pillar 0** (`AdamantineDiagnosticsSystem` + `/adamantine diagnose`) |
| **High-Visibility Tile Re-Emission (`RenderTiles`/`DrawTiles`)** | `cave_dark`: `draw = 9.61 ms` (`67.9 FPS`, 2 spikes); `~10%` CPU on rapid camera pan | `Main.DoDraw` re-renders full `tileTarget`/`tile2Target`/`wallTarget`/`backgroundTarget` every 4 frames (`renderCount`) or all 5 targets in 1 frame when moving past `offScreenRange`. | **Pillar 4** (Audit & Chunked/Dirty-Target R&D) |

---

## 2. The 5 Pillars of Adamantine v2.0

### Pillar 0 — Structured Observability & Agent-Friendly Diagnostics (`AdamantineDiagnosticsSystem.cs`)
**Goal:** Make every optimization measurable in-game and machine-readable for both Workshop users and AI agents with zero idle overhead.

- **Always-on Zero-Alloc Frametime Ring Buffer** (integrated with `FrameBudgetGovernorSystem`):
  - Tracks last 120 frames via `Stopwatch.GetTimestamp()` (~15 ns/frame, 0 B alloc).
  - Exposes live `AvgDtMs`, `LiveFps`, `P50Ms`, `P95Ms`, `P99Ms`, `MaxMs`, `SpikesOver20Ms`.
- **`/adamantine diagnose [frames]`** (default `180`, range `60–1800`; `/adamantine diagnose now` for instant snapshot):
  - Captures frametime percentiles, GC0/1/2 deltas, `Alloc KB/f`, `Update`/`Draw` breakdown (`InGameProfilerSystem`), all kernel counters (including `FnaEmptyBatchSkips`, `TileBatchZeroAllocGets`, `GovernorLevel`, `SimdBackend`), loaded mod census, and automatic **Health Advisories** (e.g., *Not Quite Nitrate* conflict, `Lights` mod warning, `ParityDebugMode` active, `LowLatencyGc` on <=16 GB RAM, native bridge fallback, `MasterEnabled = false`).
  - Writes deterministic JSON to `<SavePath>/adamantine-diagnose.json` (`schemaVersion: 2`) AND logs a concise 4-line summary to chat + `client.log`.
- **Extended `/adamantine status` & `/adamantine profile`**:
  - Adds `FNA(skip/tot, vb0)`, `Gov(lvl, ema, p99)`, and GC/alloc summary to `/adamantine profile`.

### Pillar 1 — Native SIMD Parity (`aarch64` NEON Intrinsics) & ABI v2 Roadmap (`native/src/light.rs`)
**Goal:** Bring Apple Silicon (`M1–M4`, `aarch64-apple-darwin`) to the same hand-tuned SIMD tier as `x86_64` AVX2 while preserving **bit-exact `0.000E+000` parity** and `ABI v1` backwards compatibility.

- **Stage 1A (Implemented in `v2.0` — keeps `ABI v1`):**
  - Full `#[cfg(target_arch = "aarch64")]` NEON kernel suite in `native/src/light.rs`:
    - `transpose_8x8_regs_neon` (`vtrn1q_f32`/`vtrn2q_f32`/`vcombine_f32`) + pointer-direct `transpose_v_to_h_strip_f32_neon` / `transpose_h_to_v_strip_f32_neon`
    - `transpose_8x8_u8_neon` (`vzip1`/`vzip2` across 8/16/32-bit lanes — 12 ops for 64 bytes)
    - `blur_strip_achromatic_neon<USE_CUTOFF>` (branchless `vtstq_u32` + `vbslq_f32`, IEEE-754 `vmaxnmq_f32`)
    - `blur_strip_rgb_neon<USE_CUTOFF>` (in-register `vqtbl2q_u8` 8-float LUT lookup or direct 2×4-lane NEON)
    - `unpack_h_to_col_strip_neon` using hardware **`vst3q_f32`** (single-instruction AoS3 interleaved store!)
  - Verified bit-exact (`0.000E+000`) on real Apple Silicon hardware in GitHub Actions `macos-latest` (`cargo test` + `cargo clippy --all-targets -- -D warnings`) and bundled into Universal2 `mod/Native/libadamantine.dylib`.
  - Portable `wide = "0.7"` fallback preserved untouched for non-AVX2 `x86_64` and any future architectures.
- **Stage 1B (Future `ABI v2` — gated by profiler proof):**
  - Unified native tile/wall visibility bitmask + fused `LightScan` + `LightBlur` + `ColorSlice` buffer if managed `P3 LightScan` ever regresses >1.0 ms on new modpacks. (Currently P3 is already `0.3–0.6 ms` in pure C# after Phase 3.16–3.22, so `ABI v1` remains optimal until a larger contiguous native pipeline pays for FFI pinning.)

### Pillar 2 — FNA Batching Hygiene & Idle Mod Renderer Gating (`FastFnaBatchSystem.cs` + `FastModCompatSystem.cs`)
**Goal:** Eliminate verified FNA CPU/alloc overhead and idle third-party renderers without changing a single rendered pixel.

- **`FastFnaBatchSystem.cs` (`EnableFastFnaBatch`, default `true`, `/adamantine fna on|off`):**
  1. **Empty `Main.spriteBatch` Flush Skip (`ILHook` on `SpriteBatch.FlushBatch()`):**
     - **Critical IL Invariant:** `Terraria.Graphics.TileBatch.Begin(7)` intentionally calls `this._spriteBatch.Begin(...); this._spriteBatch.End();` with `0` sprites on its **private** `TileBatch._spriteBatch` to bind its vertex buffer and apply `spriteEffectPass`!
     - Therefore, Adamantine **ONLY** skips `PrepRenderState()` when:
       `AdamantineConfig.FastFnaBatchEnabled && ReferenceEquals(sb, Main.spriteBatch) && numSprites == 0 && customEffect is null`.
     - Never touches `TileBatch._spriteBatch`, never touches `SpriteSortMode.Immediate`, never touches custom effects or mod-private `SpriteBatch` instances.
  2. **Zero-Alloc `TileBatch` Primary VertexBuffer Lookup (`ILHook` on `TileBatch.DrawBatch()` & `TileBatch.SortedDrawBatch()`):**
     - Replaces `GraphicsDevice.GetVertexBuffers()[0].VertexBuffer` (`newarr` + `Array.Copy` every batch) with direct Expression-compiled read of `GraphicsDevice.vertexBufferBindings[0].VertexBuffer` (with safe fallback to `GetVertexBuffers()`).
- **`FastModCompatSystem.cs` (`TryPatchFargoFlameFieldRenderer` in `PostSetupContent()`):**
  - Replaces `Main.projectile.Where(...).Any()` + 1000× `ModContent.ProjectileType<AbomDeathray>()` in both `FlameFieldRenderer.PrepareTarget` (`Main.OnPreDraw`) and `FlameFieldRenderer.DrawProjectiles` (`On_Main.DrawProjectiles`) with a tick-cached zero-alloc direct scan `HasActiveAbomDeathrayFast()`.

### Pillar 3 — Dynamic Frame-Budget Governor (`FrameBudgetGovernorSystem.cs`)
**Goal:** Smoothly hold `>= 60 FPS` under unexpected combat/thermal/power-saver pressure while doing **strictly zero work** when frames are already within budget.

- **Config:** `EnableFrameBudgetGovernor` (default `true`), `TargetFrameBudgetMs` (default `15.0f`, range `8.0–25.0 ms`), live toggle `/adamantine governor on|off` and `/adamantine budget <ms>`.
- **Hysteresis State Machine** (pure deterministic function `ComputeNextState(...)`, unit-tested in `HeadlessTestSuite`):
  - **Level 0 (Idle/Normal):** `EMA <= target` → zero overrides; 100% vanilla/user config intervals.
  - **Level 1 (Elevated):** `EMA > target` for `>= 15` consecutive frames → `EffectiveMiniMapInterval >= 8`, `EffectiveMetricsInterval >= 4`, `EffectiveDustCap <= 1200`.
  - **Level 2 (High Pressure):** `EMA > target * 1.25` for `>= 15` consecutive frames → `EffectiveMiniMapInterval >= 12`, `EffectiveMetricsInterval >= 6`, `EffectiveLiquidInterval = 10` (6 Hz), `EffectiveDustCap <= 600`, suppresses cosmetic rain draw during peak.
  - **De-escalation:** drops 1 level after `>= 45` consecutive frames below `target * 0.80` (no oscillation/flicker).
  - **Never** touches `customData` boss telegraphs, hitboxes, gameplay physics, or lighting accuracy.
  - **Master Toggle / Unload:** immediately resets to Level 0 when `!AdamantineConfig.MasterEnabled` or on `OnWorldUnload()` / `Unload()`.

### Pillar 4 — Tile Target / Chunked Render Audit & Next-Gen Guardrails
**Goal:** Evaluate incremental/chunked tile rendering rigorously before committing to invasive `Main.DoDraw` rewrites.

- **IL Finding (`Main.DoDraw` `IL_0339..IL_08e4`):**
  - Terraria already caches tiles/walls/backgrounds into 4 `RenderTarget2D`s (`tileTarget`, `tile2Target`, `wallTarget`, `backgroundTarget`) with `offScreenRange` margin and round-robin `renderCount = 0..3` (1 target/frame = 15 Hz refresh when stationary).
  - Re-rendering all 5 targets in a single frame only happens when `renderNow == true` or camera moves beyond `offScreenRange` (`~192 px`).
  - Replacing `tileTarget` with multi-chunk dirty-rect targets carries high mod compatibility risk (`TileDrawing.PreDrawTiles`, `PostDrawTiles`, `TileLoader.SpecialDraw`, Calamity/Spirit/Luminance shaders expecting `Main.tileTarget` dimensions & `Main.sceneTilePos`).
- **Safe Incremental Path (Pillar 4 Guardrails):**
  1. Keep `Main.tileTarget` / `sceneTilePos` contract 100% intact for modpacks.
  2. Optimize **inside** `RenderTiles`/`RenderWalls` first (already achieved: `FastBlackSolidCull`, `FastSlicedTile`, `WallFastIL`, `FastRenderBlack`, plus Pillar 2's `TileBatch` zero-alloc VB & empty `Main.spriteBatch` flush skip).
  3. Only attempt partial-strip dirty-target updates behind an opt-in experimental flag if a future real-GPU trace proves `RenderTiles` > 4 ms during rapid flight after Pillars 1–3.

---

## 3. Agent-Friendly Engineering Contract

### Quick Commands for Verification & Debugging
```bash
# 1. Full local verification gate (Rust tests, clippy/check -D warnings, portable .so + .tmod, 11/11 real-CLR headless)
RUSTFLAGS="-C target-cpu=x86-64" ./scripts/verify.sh

# 2. Real-GPU headless A/B suite (requires Steam running + gamescope)
./scripts/autotest-client.sh --modpack --scenarios savanna,spirit_ocean,cursed_coffin,squirrel_workshop,inventory_open,worm_boss_cluster,proj_barrage,underworld --frames 150 --warmup 30

# 3. Real-GPU CPU / GC Speedscope trace
./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 120 --warmup 30 --pass-mode adm --trace --trace-profile gc-verbose

# 4. In-game structured diagnostics (writes <SavePath>/adamantine-diagnose.json)
#    /adamantine diagnose        (180-frame capture + JSON export + health advisories)
#    /adamantine diagnose now    (instant snapshot from 120-frame ring buffer)
```

### Hard-Won v2.0 Invariants (Add to Mental Checklist)
1. **NEVER skip `PrepRenderState()` on `TileBatch._spriteBatch`:** `TileBatch.Begin(7)` calls `_spriteBatch.Begin(); _spriteBatch.End();` with `0` sprites specifically to prepare GPU state & vertex buffers. Only skip empty flushes on `ReferenceEquals(sb, Main.spriteBatch) && customEffect == null`.
2. **Use `vmaxnmq_f32` (not `vmaxq_f32`) in ARM64 NEON:** `vmaxnmq_f32` matches IEEE-754 `f32::max` (`maxNum`) for bit-exact `0.000E+000` parity with `blur_scalar_reference`.
3. **Never let `FrameBudgetGovernor` run when `MasterEnabled == false`:** Level must drop to `0` immediately on `/adamantine off`, config change, `OnWorldUnload`, and `Unload()`.
4. **Keep `adamantine-diagnose.json` schema backwards-compatible (`schemaVersion: 2`)** so external scripts and agents can parse it deterministically.

---

## 4. Implementation & Verification Status Tracker

| Pillar | Component | Status | Verification Gate |
| --- | --- | --- | --- |
| **Pillar 0** | `AdamantineDiagnosticsSystem.cs` (`/adamantine diagnose [frames\|now]` + `schemaVersion=2` JSON + 9 health advisories) + extended `InGameProfilerSystem` & `AutoTestHarnessSystem` CSV/JSON | **Verified (Headless + Live GPU)** | `HeadlessTestSuite` (`V2(fna/gov/diag)`) + `autotest-20261230-195127` & `200456` CSV/JSON |
| **Pillar 1** | `native/src/light.rs` ARM64 NEON intrinsics (`transpose_8x8_u8`, `transpose_4x4_neon`, `blur_strip_achromatic_neon`, `blur_strip_rgb_neon` `vqtbl2q_u8`/`vmaxnmq_f32`, `vst3q_f32` unpack) | **Verified (Real Apple Silicon CI)** | GitHub Actions `52853802742` (`macos-latest` `arm64` `cargo clippy -D warnings` + `5/5` bit-exact `cargo test` `0.000E+000`) + Universal2 `libadamantine.dylib` (`425 KB arm64 + 613 KB x86_64`) |
| **Pillar 2** | `FastFnaBatchSystem.cs` (empty `Main.spriteBatch` flush skip + zero-alloc `TileBatch` VB) + `FastModCompatSystem.TryPatchFargoFlameFieldRenderer` | **Verified (Real-GPU A/B)** | `autotest-20261230-195127`: **`18,810–20,475` empty flushes skipped (~104–114/frame)**, `216–445` zero-alloc VB reads, `360` FlameField skips, **`8/8 gc=0/0/0`**, `worm_boss_cluster 6.37 → 5.87 ms (3.55×)`, `proj_barrage 5.08 → 4.32 ms (98.3 FPS)`, `squirrel_workshop VisDiff 0.10%`, `Effect.INTERNAL_applyEffect 5.8% → 2.93%` (`200625` trace) |
| **Pillar 3** | `FrameBudgetGovernorSystem.cs` (VSync-free `workMs` monitor via `Main.OnPreDraw` + `PostDrawInterface` + `Pre/PostUpdate` + 120f `dtMs` ring buffer + hysteresis L0/L1/L2) | **Verified (Headless + Real-GPU)** | Deterministic state-machine & NaN safety in `HeadlessTestSuite`; `adm_gov_lvl = 0` across all 10 real-GPU scenarios (`work <= 8.13 ms << 15.0 ms` — zero false positives!) |
| **Pillar 4** | Tile Target / `cave_dark` IL audit + 15s `--journey` continuous traversal suite (`210433` trace + 4 traversal fixes: `ScarecrowSlot.DrawHat` frustum cull, `DrawInfoAccs` + `TileMerger` asset cache, single-pass dry `FastLiquidSystem`) | **Verified (Headless + 15s GPU A/B)** | `HeadlessTestSuite` (`V2(fna/gov/diag/trav)`) + `--journey` (`212139` vs `v0.1.3` `212446`): **`2.37–2.63×` vs Vanilla** (`72.2–97.6 FPS`, `360 → 14` spikes `-96.1%`, `-82%` to `-94%` alloc) and **`1.39–1.47×` vs `v0.1.3`** (`274 → 14` spikes `-94.9%`); `3,960` off-screen scarecrows + `26,235` `ModContent.Request` + `439` dry `PrepareDraw` skipped |

## 5. Verified Real-GPU A/B Results (`autotest-20261230-195127`, 28 Mods, `1920×1200`, `balanced`)

| Scenario | Van Work | **Adm Work** | Speedup | Van FPS → **Adm FPS** | Alloc KB/f | GC (0/1/2) | Empty FNA Skips (`180f`) | Zero-Alloc VB | Flame Skips | Gov Lvl |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `savanna` | `8.80 ms` | **`2.99 ms`** | **`2.94×`** | `61.4 → 102.2` | `144.1 → 36.7` | `0/0/0` | `19,890` (`111/f`) | `445` | `360` | `0` |
| `spirit_ocean` | `6.82 ms` | **`2.88 ms`** | **`2.37×`** | `68.7 → 100.5` | `118.8 → 17.1` | `0/0/0` | `20,067` (`111/f`) | `308` | `360` | `0` |
| `cursed_coffin` | `9.46 ms` | **`2.97 ms`** | **`3.19×`** | `60.8 → 108.5` | `115.8 → 13.5` | `0/0/0` | `19,807` (`110/f`) | `255` | `360` | `0` |
| `squirrel_workshop` | `8.16 ms` | **`2.89 ms`** | **`2.82×`** | `60.6 → 99.4` | `140.4 → 14.1` | `0/0/0` | `20,070` (`111/f`) | `404` | `360` | `0` |
| `inventory_open` | `8.61 ms` | **`2.72 ms`** | **`3.16×`** | `57.5 → 100.0` | `127.5 → 18.9` | `0/0/0` | `18,810` (`105/f`) | `222` | `360` | `0` |
| `worm_boss_cluster` | `20.81 ms` | **`5.87 ms`** | **`3.55×`** | `40.1 → 74.4` | `272.0 → 35.8` | `0/0/0` | `19,352` (`108/f`) | `294` | `360` | `0` |
| `proj_barrage` | `13.57 ms` | **`4.32 ms`** | **`3.14×`** | `50.8 → 98.3` | `251.0 → 26.0` | `0/0/0` | `19,359` (`108/f`) | `226` | `360` | `0` |
| `underworld` | `7.71 ms` | **`2.80 ms`** | **`2.76×`** | `63.8 → 102.9` | `119.5 → 13.7` | `0/0/0` | `20,475` (`114/f`) | `216` | `360` | `0` |
| *Real save `custom_spot` (`200456`)* | `20.80 ms` | **`6.90 ms`** | **`3.01×`** | `33.7 → 62.4` | `325.4 → 42.9` | `0/0/0` | `26,562` (`111/f`) | `750` | `480` | `0` |
| *Real save `cave_dark` (`200456`)* | `17.36 ms` | **`8.13 ms`** | **`2.14×`** | `37.5 → 54.8` | `317.4 → 44.2` | `0/0/0` | `27,062` (`113/f`) | `636` | `480` | `0` |

## 6. Long 15s Continuous Traversal (`--journey`): Vanilla vs `v0.1.3` vs `v2.0` (`212139` & `212446`)

Measured on the isolated disposable 28-modpack world (`AdamantineBench`, `6400×1800`, `1920×1200`, `balanced`, `900` measured frames / ~15s per pass + `90f` warmup pre-sweep eliminating cold-start Pass-0 bias + sustained boss HP in `mobile_boss_arena`):

| Scenario (`900f` / 15s) | Vanilla Work / FPS / Spk | `v0.1.3` Work / FPS / Spk | **`v2.0` Work / FPS / Spk** | Alloc (`Van → 0.1.3 → v2.0`) | Speedup (`vs Van` / `vs 0.1.3`) |
| --- | --- | --- | --- | --- | --- |
| `jungle_to_hell_descent` | `10.16 ms` / `56.8` / `89` | `5.78 ms` / `68.0` / `56` | **`4.11 ms` / `92.1` / `2`** | `170 → 64.7 → 16.8 KB/f` | **`2.47×`** / **`1.41×`** |
| `surface_flight_sweep` | `8.37 ms` / `61.5` / `12` | `4.42 ms` / `74.4` / `33` | **`3.18 ms` / `97.6` / `0`** | `282 → 95.5 → 17.6 KB/f` | **`2.63×`** / **`1.39×`** |
| `mobile_boss_arena` | `13.30 ms` / `48.3` / `211` | `8.17 ms` / `57.0` / `120` | **`5.55 ms` / `72.2` / `9`** | `281 → 98.3 → 51.5 KB/f` | **`2.39×`** / **`1.47×`** |
| `biome_grand_tour` | `11.50 ms` / `58.1` / `48` | `7.05 ms` / `64.2` / `65` | **`4.86 ms` / `87.6` / `3`** | `176 → 82.5 → 21.0 KB/f` | **`2.37×`** / **`1.45×`** |

## 7. Round 16–17 Polish & Full Historical Version Registry (`ZBenchHarness`)

Using standalone `ZBenchHarness` (`tools/bench-harness/`) + `./scripts/bench-registry.sh --all`, all 8 versions (**Pure `no-adamantine`** + untouched **`v0.1.0`..`v0.1.6`** + **`v2.0-dev`**) were measured across both **`normal`** (10 scenarios) and **`journey`** (4 × 15s = `3,600` frames). Full tables, sub-phase X-rays, 1-second timelines, and spike forensics live in [`docs/BENCHMARK_HISTORY.md`](BENCHMARK_HISTORY.md) (`benchmarks/history.json`).

**Round 16–17 Optimizations (guided by `gc-verbose` `220307` + CPU `210433` traces, `V2(fna/gov/diag/trav/r16)`):**
1. `TriggersSet.Reset()` zero-alloc (`10.75%` of remaining GC allocs → `0 B/tick` via `[ThreadStatic]` `Keys.CopyTo`).
2. `WindGrid.ScanPlayer()` zero-alloc in-place `ILHook` (`Collision.GetTilesIn` → `[ThreadStatic]` `List<Point>`).
3. `SyncLastVisualizedItem` expanded field check + `120`-tick safety refresh (`8×` fewer `Item.Clone()` calls).
4. Zero-`SyncProxy` `TileDrawing.GetTileDrawData` in-place `ILHook` detaching & inlining `SpiritReforged.FrameHeightSet.ModifyHeight` + `Daybreak.DaybreakTileSets.GetTileDrawData_CopyDataWhenRequested` with direct cached arrays (restored on `/adamantine off` & `Unload()`) — cut `D:renderTiles` from `0.523 → 0.480 ms` (`normal`) and `0.728 → 0.677 ms` (`journey`).
5. `FargowiltasSouls.BestiaryRespriteSystem.UpdateUI` state-change gate (`3.78%` GC → `0 B/frame`).
6. `Fargowiltas.PotionBagSystem.AnyCompletedPotions` zero-alloc direct dictionary scan (`1.14%` GC → `0 B/frame`).
7. `SpiritReforged` 8× `TileMerger.DrawMerge` constant `params int[]` IL array hoist (`3.67%+` GC → `0 B/tile`).
8. `SpiritReforged.RadiantPlayer.PreUpdate` zero-alloc pet loop (`1.84%` GC + `32 ms` LINQ eliminated).
9. `TeamSpectate.UI.UISystem.ModifyInterfaceLayers` cached `LegacyGameInterfaceLayer` (`1.18%` GC → `0 B/frame`).
*(Rejected & logged in `AGENTS.md`: hooking `TimeLogger.DetailedDrawTime/Reset` broke .NET 8 JIT inlining across ~30 `Main.DoDraw` callsites and regressed `D:other +0.056–0.079 ms`.)*

| Suite | Pure `no-adamantine` | `v0.1.6` | **`v2.0-dev` (Final)** | Gain vs Pure | Gain vs `v0.1.6` |
| --- | --- | --- | --- | --- | --- |
| **`normal` (10 scenarios)** | `9.88 ms` / `59.9 FPS` / `313.3 KB/f` / `183` spk / `10/4/0` GC | `4.43 ms` / `93.0 FPS` / `28.0 KB/f` | **`4.08 ms` / `98.5 FPS` / `21.5 KB/f` / `1` spk / `0/0/0` GC** | **`2.42×`**, **`-93.1%` alloc**, **`-197 MB` RSS** | **`-7.9%` work**, **`-23.2%` alloc**, `rTiles -8.2%` |
| **`journey` (4 × 15s)** | `10.00 ms` / `58.8 FPS` / `364.5 KB/f` / `375` spk / `17/3/0` GC | `4.59 ms` / `89.8 FPS` / `38.0 KB/f` | **`4.39 ms` / `94.7 FPS` / `34.8 KB/f` / `13` spk** | **`2.27×`**, **`-90.5%` alloc**, **`-273 MB` RSS** | **`-4.4%` work**, **`-8.4%` alloc**, `rTiles -7.0%` |

See [`docs/PROFILING.md`](PROFILING.md#32c-long-15s-continuous-traversal--mobile-combat---journey-vanilla-vs-v013-vs-v20-profilesautotest-20261230-212139--212446) for full P95/P99 metrics and remaining post-`v2.0` traversal bottlenecks.

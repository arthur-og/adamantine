# Profiling Runbook (`dotnet-trace` + Speedscope + Criterion)

## 1. Prerequisites

Enter the Nix devShell (provides `dotnet` 8 SDK + Rust):
```bash
nix develop
```

Install `dotnet-trace` (once per machine, into `~/.dotnet/tools`):
```bash
dotnet tool install --global dotnet-trace
export PATH="$HOME/.dotnet/tools:$PATH"
```

Optional — decompile `LightMap` directly from your installed `tModLoader.dll`:
```bash
dotnet tool install --global ilspycmd
ilspycmd -t Terraria.Graphics.Light.LightMap \
  "$HOME/.local/share/Steam/steamapps/common/tModLoader/tModLoader.dll"
```

## 2. Capturing a tModLoader Trace (Phase 0 & Phase 4)

1. Launch tModLoader and enter a reproducible heavy combat scenario (e.g., Calamity late-game boss with dense projectiles/dust).
2. Run the helper script in another terminal:
   ```bash
   ./scripts/profile-tml.sh baseline-boss 45
   ```
   This finds the running `tModLoader` PID, records 45 seconds with `dotnet-trace`, and writes `profiles/baseline-boss-<timestamp>.speedscope.json`.
3. Open <https://www.speedscope.app/> (runs 100% locally in browser) and load the `.speedscope.json` file.
4. Switch to **Left Heavy** view and record the table below.

## 3. Automated Real-GPU Headless A/B & Trace Pipeline (`scripts/autotest-client.sh`)

`scripts/autotest-client.sh` + `mod/Core/AutoTestHarnessSystem.cs` run real `tModLoader` inside `gamescope --backend headless` on the real GPU (`1920×1200`, isolated `-tmlsavedirectory`, zero audio/window, never touches user saves or Steam Cloud), writing `report.csv`, `report.json`, `run.log`, and optional `.speedscope.json` / `.nettrace` into `profiles/autotest-<timestamp>/`.

```bash
# Quick 5-scenario vanilla A/B
./scripts/autotest-client.sh --quick

# Full 28-modpack 8-scenario biome + boss A/B
./scripts/autotest-client.sh --modpack \
  --scenarios savanna,spirit_ocean,cursed_coffin,squirrel_workshop,inventory_open,worm_boss_cluster,proj_barrage,underworld \
  --frames 150 --warmup 30

# CPU sampling trace (IMPORTANT: omit --trace-profile; "cpu-sampling" is NOT a valid dotnet-trace profile!)
./scripts/autotest-client.sh --modpack --scenarios worm_boss_cluster --frames 240 --warmup 180 --pass-mode adm --trace

# GC allocation trace (valid profile: gc-verbose)
./scripts/autotest-client.sh --modpack --fargo-spirit --frames 120 --warmup 30 --pass-mode adm --trace --trace-profile gc-verbose
```

### 3.1 Verified 28-Modpack `power-saver` A/B (`v0.1.5` / Phase 3.20 — `profiles/autotest-20261228-214308/report.csv`)

Measured at `1920×1200`, `150` measured frames + `30` warmup frames, all 28 active mods (`Fargowiltas`, `FargowiltasSouls 2.0`, `SpiritReforged`, `MagicStorage`, `Daybreak`, `TileHelper`, etc.) — **8/8 scenarios `>= 60 FPS` wall-clock, `0` frame spikes**:

| Scenario | Vanilla (work / FPS) | Adamantine (work / FPS) | Work Speedup | Spikes (`>25ms`) | Alloc (`KB/f`) | Adm GC (`0/1/2`) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `savanna` | `18.45 ms` / `50.0` | `6.71 ms` / **`103.9`** | `2.75×` | `34 → 0` | `149.9 → 41.1` | `0/0/0` |
| `spirit_ocean` | `14.30 ms` / `61.6` | `8.49 ms` / **`87.5`** | `1.68×` | `8 → 0` | `124.7 → 25.0` | `0/0/0` |
| `cursed_coffin` | `20.34 ms` / `46.7` | `7.28 ms` / **`95.2`** | `2.80×` | `36 → 0` | `111.8 → 18.6` | `1/0/0` |
| `squirrel_workshop` | `16.21 ms` / `56.6` | `6.27 ms` / **`114.0`** | `2.58×` | `20 → 0` | `144.3 → 17.6` | `0/0/0` |
| `inventory_open` | `14.99 ms` / `60.0` | `5.63 ms` / **`116.9`** | `2.66×` | `8 → 0` | `129.4 → 20.5` | `0/0/0` |
| **`worm_boss_cluster`** | `44.09 ms` / `22.1` | `15.13 ms` / **`60.6`** | **`2.91×`** | **`150 → 0`** | `276.4 → 49.0` | **`0/0/0`** |
| **`proj_barrage`** | `32.55 ms` / `29.7` | `11.74 ms` / **`73.1`** | `2.77×` | **`136 → 0`** | `251.4 → 36.3` | **`0/0/0`** |
| `underworld` | `16.66 ms` / `55.1` | `6.00 ms` / **`113.9`** | `2.78×` | `28 → 0` | `125.1 → 17.1` | `0/0/0` |

### 3.2 Final Verified 28-Modpack A/B — `v0.1.5` / Round 14 / Phase 3.21 (`profiles/autotest-20261229-175605/report.csv`, `balanced`, `FargowiltasSouls v2.0.0.17`)

Measured at `1920×1200`, `150f + 30f` warmup, all 28 mods + all 9 Round 14 patches + dynamic Roslyn resilience — **8/8 scenarios `gc=0/0/0` (zero GC collections across 1,200 measured frames), `71.9–113.9 FPS`, `-74%` to `-89%` allocations**:

| Scenario | Vanilla (work / FPS) | Adamantine (work / FPS) | Work Speedup | Spikes (`>25ms`) | Alloc (`KB/f`) | Adm GC (`0/1/2`) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `savanna` | `9.93 ms` / `50.3` | `3.51 ms` / **`91.0`** | `2.83×` | `36 → 0` | `149.0 → 38.5` | **`0/0/0`** |
| `spirit_ocean` | `7.20 ms` / `63.6` | `3.67 ms` / **`97.3`** | `1.96×` | `10 → 0` | `120.7 → 18.4` | **`0/0/0`** |
| `cursed_coffin` | `9.69 ms` / `57.5` | `3.18 ms` / **`109.8`** | `3.05×` | `13 → 0` | `112.5 → 14.4` | **`0/0/0`** |
| `squirrel_workshop` | `8.07 ms` / `63.2` | `3.11 ms` / **`113.9`** | `2.59×` | `7 → 0` | `136.4 → 14.6` | **`0/0/0`** |
| `inventory_open` | `8.47 ms` / `54.2` | `3.06 ms` / **`90.4`** | `2.77×` | `28 → 1` | `127.0 → 18.2` | **`0/0/0`** |
| **`worm_boss_cluster`** | `19.97 ms` / `40.8` | `6.37 ms` / **`71.9`** | **`3.13×`** | **`63 → 0`** | **`271.4 → 37.7`** | **`0/0/0`** |
| **`proj_barrage`** | `13.82 ms` / `48.4` | `5.08 ms` / **`77.9`** | `2.72×` | **`38 → 0`** | **`251.5 → 28.0`** | **`0/0/0`** |
| `underworld` | `7.58 ms` / `64.0` | `2.97 ms` / **`100.1`** | `2.56×` | `5 → 0` | `120.3 → 14.4` | **`0/0/0`** |

### 3.2b Round 15 Real-World `Unhurting_Salt` + 28-Modpack A/B (`profiles/autotest-20261230-132630` & `132832`)

Targeted fixes driven by real-GPU Speedscope profiling of `Unhurting_Salt` + `arthur2` (Large `8400×2400` world, 30 completed `Fargowiltas` `PotionCooler` potions, 6 `FargowiltasSouls` enchantments, permanent Spelunker/Night Owl/Dangersense/Hunter):
- **`Unhurting_Salt` `custom_spot` (`132630`, `180f`):** Vanilla `24.05 ms` (`39.3 FPS`, `75` spikes, `327.9 KB/f`) → Pre-R15 Adamantine `7.70 ms` (`62.6 FPS`, `7` spikes, `186.8 KB/f`, `solid_cull=0`) → **Post-R15 Adamantine `6.78 ms` (`116.1 FPS`, `3.55×`, `0` spikes, `29.9 KB/f` `-91%`, `solid_cull=243,310`)**.
- **`Unhurting_Salt` `cave_dark` (`132630`, `180f`, Spelunker+NightOwl+Dangersense+Inferno):** Vanilla `23.14 ms` (`40.9 FPS`, `79` spikes, `331.0 KB/f`) → **Post-R15 Adamantine `12.68 ms` (`67.9 FPS`, `1.83×`, `44.1 KB/f`, `solid_cull=65,367`)**.
- **28-Modpack 8-Scenario Gate (`132832`, `120f`, `8/8 gc=0/0/0`, `411 → 0` spikes):** `savanna` `103.8 FPS (3.32×)`, `spirit_ocean` **`109.7 FPS (2.82×)`** (up from `1.96×` via 3-slot `_viscosityMaskChain` ring-buffer cache + zero-SyncProxy inlined `WaterAlpha`), `cursed_coffin` `108.6 FPS (3.33×)`, `squirrel_workshop` `118.0 FPS (3.34×)`, `inventory_open` `114.3 FPS (3.01×)`, `worm_boss_cluster` `61.3 FPS (3.20×, 119→0 spikes)`, `proj_barrage` `72.9 FPS (3.03×, 108→0 spikes)`, `underworld` `118.0 FPS (3.42×)`.

### 3.3 Full 42-Scenario `power-saver` A/B & GC Progression

- **42-scenario vanilla `power-saver` sweep (`115317`, `1920×1200`, `180f` each = `7,560` frames):**
  - Mean allocation: **`96.4 → 16.0 KB/f`** (**`-83.4%`**, `6.04×` fewer allocations)
  - Total GC collections across all 42 scenarios: **`19 → 1`**
  - Frame spikes (`>25 ms`): **`565 → 0`** (**ZERO spikes across all 42 scenarios**)
  - Peak RSS: **`1,380 → 1,357 MB`**
- **28-modpack `gc-verbose` allocation progression (`200617 → 201700 → 202536 → 214308`):**
  - Total `gc-verbose` events: `11,348 → 8,414 → 6,916` (`-39%` before Round 5), followed by Round 5–13 cutting per-frame allocations to `17.1–49.0 KB/f` (`-72%` to `-88%` vs vanilla, `gc=0/0/0` on 7/8 scenarios).
  - Eliminated top allocation hotspots: `TilePaintSystemV2` (`28.7% → 0%`), `ChatManager`/`Regex.Split` (`15.17% → 0%`), `PlayerDrawLayer.ResetVisibility` (`9.55% → 0%`), `EquipLoader.GetEquipTexture` (`8.11% → 0%`), `VanillaMergeTile.PostDraw` (`7.35% → 0%`), `FargoUIManager` (`4.04% → 0%`), `FargoGlobalNPC.PreAI` (`2.51% → 0%`), `ExtraDrawOnPlayer.ResetEffects` (`1.21% → 0%`).

## 4. Rust Microbenchmarks (`criterion`)

Run native kernel benchmarks independently of Terraria:
```bash
RUSTFLAGS="-C target-cpu=native" cargo bench --manifest-path native/Cargo.toml --bench light_blur
```

Measured local benchmarks (`target-cpu=native`, AVX2+FMA, 2 blur passes, `zero_cutoff = 0.0185`):

| Benchmark | v3 Best (Rayon) | **v4 (`t1`, zero-Rayon)** | v4 (`t2`) | v4 (`t4`) | Rust Scalar | Speedup (v4 vs scalar) |
| --- | --- | --- | --- | --- | --- | --- |
| `light_blur_2passes` (`160 × 100`, uniform) | `218.8 µs` | **`96.3 µs`** | `136.5 µs` | `191.2 µs` | `711.7 µs` | **7.39×** |
| `light_blur_2passes` (`160 × 100`, mixed liquid) | `372.3 µs` | **`108.0 µs`** | `137.4 µs` | `176.0 µs` | `683.8 µs` | **6.33×** |
| `light_blur_2passes` (`240 × 140`, uniform) | `548.2 µs` | **`310.6 µs`** | `555.8 µs` | `435.8 µs` | `2,173.5 µs` | **7.00×** |
| `light_blur_2passes` (`240 × 140`, mixed liquid) | `560.3 µs` | **`246.2 µs`** | `312.3 µs` | `263.7 µs` | `1,439.6 µs` | **5.85×** |
| `spatial_rebuild_200npcs_32x20` | `6.33 µs` | **`2.77 µs`** | — | — | — | — |

Key finding: **single-threaded AVX2 (`t1`) beats `t2` and `t4` on every tested grid up to `240×140`** because eliminating Rayon fork-join barriers and E-core wake-up jitter dominates once fused RGB ILP + `vpermps` mask LUT cuts compute under ~250 µs. `light.rs` now auto-dispatches single-threaded for `w * h <= 40,000` regardless of `WorkerThreads`, and `EngineState::new(1)` spawns zero background threads.

## 5. Headless Deterministic C# ↔ Rust Parity & Benchmark Suite (Real `tModLoader.dll`)

Executed automatically by `./scripts/verify.sh` using tModLoader's bundled `.NET 8` runtime in an isolated temporary save directory (flips `side = Both` only in the temp copy so `-server` runs `Mod.Load()` with zero audio/GPU windows and zero manual gameplay).

Measured on `tModLoader v2026.10.3.1` (`Intel Core Ultra 5 125U`, `target-cpu=native` AVX2+FMA, v4 fused RGB ILP + AVX2 8×8 transpose + 1-byte `vpermps` mask LUT):

| Kernel / Scenario | Parity vs Vanilla | Vanilla C# | Adamantine (Rust FFI) | Speedup |
| --- | --- | --- | --- | --- |
| `LightMap.Blur` (`160×100`, 2 passes, portable `x86-64` AVX2 achromatic fast-path) | **0.000E+000 (bit-exact)** | 1.793 ms/frame | **0.093 ms/frame** | **19.25×** |
| `LightMap.Blur` (`240×140`, 2 passes, BossArena, portable `x86-64` AVX2) | **0.000E+000 (bit-exact)** | 2.519 ms/frame | **0.229 ms/frame** | **10.98×** |
| `LightMap.Blur` (`160×100`, WithWater) | `meanErr = 8.287E-003` (vanilla uses random water shimmer) | — | — | — |
| `SpatialGrid` (`500 proj × 200 NPCs`) | **500/500 exact (100%)** | 181.7 µs/tick | **16.8 µs/tick** | **10.81×** |
| `DustCull` (`6000 particles`, protected bitset) | **6000/6000 exact (100%)** | — | **16.7 µs/tick** | — |
| `GetColor4Slice` (`Color[4]`, `200k` calls, flat cache + `gb==1f`) | **1632/1632 bit-exact** | 44.38 ms | **5.36 ms** | **8.28×** |
| `GetColor9Slice` (`Color[9]`, `200k` calls, all-zero 3×3 + `gb==1f`) | **1632/1632 bit-exact** | 85.89 ms | **6.45 ms** | **13.31×** |
| `GetCornerColors` (`VertexColors`, `200k` calls, 3-col streaming) | **3200/3200 bit-exact** | 27.72 ms | **7.56 ms** | **3.67×** |
| `Lighting.GetColor(x, y)` probe (`200k` calls) | *Rejected (do not hook)* | **0.74 ms** | 1.99 ms | **0.37×** (JIT devirtualizes vanilla) |
| `Utils.PlotTileArea` (`Disk r=5`, zero-alloc) | **149/149 unique tiles exact (0B alloc)** | 436.4 µs/call (`3,341` inv.) | **1.1 µs/call (`149` inv.)** | **387.30×** |
| `DrawBlack` / `RenderBlack` / `RenderWalls` / `DrawBackground` / `TileDrawing.Draw` | `BgIL(sd=2/2, coal=4/4, dir=8)` + `TileCullIL OK` + `WallFastIL OK` + `RenderBlackColMajor OK` + `ScanBind 3/3` | Per-quad 9/4-slice, per-tile trampolines, E-core `DrawBlack` | Strip-coalesced 9/4-slice, LightMap-first IL culls, column-major `DrawBlack` | Verified in 42-scenario `115317` (`0` spikes) & 28-mod `214308` (8/8 `>= 60 FPS`) |

## 6. Automated Menu Frametime Benchmark (All 31 Mods Loaded — Menu Only!)

> **Important caveat:** `ADAMANTINE_BENCH_CLIENT=1` runs on the **title screen**, which does **not** exercise in-world `Lights` (Lights And Shadows) multi-pass `RenderTarget2D` synchronization. In-world on Intel Meteor Lake with `Lights` active, FNA3D Vulkan regressed to `~41 ms/frame (~16–23 FPS)` (see [COMPATIBILITY.md](COMPATIBILITY.md)). Always validate graphics backend changes **in-world** via `/adamantine bench 300` (appends to `<SavePath>/adamantine-bench.csv`).

Measured via `ADAMANTINE_BENCH_CLIENT=1` (`ClientGpuBenchSystem.cs`, 300 frames after warmup, menu-only) on `Intel Core Ultra 5 125U` + `Intel Graphics (MTL)` (`Mesa 26.3.1`, Vulkan `1.4.363`):

| Configuration | Avg Frametime | Avg FPS | P50 | P95 | P99 | GC Gen2 (300f) | Memory RSS | Errors |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| OpenGL (FIFO VSync, Interactive GC) | 17.668 ms | 56.6 FPS | 16.595 ms | 22.630 ms | 97.038 ms | — | 1507 MB | 0 |
| Vulkan (FIFO VSync, warm cache) | 17.218 ms | 58.1 FPS | 16.544 ms | 24.717 ms | 110.628 ms | — | 1479 MB | 0 |
| **Vulkan + Mailbox VSync + `SustainedLowLatency` GC** *(menu only)* | **3.312 ms** | **301.9 FPS** | **2.168 ms** | **3.015 ms** | **23.299 ms** | **0** | **1247 MB** | **0** |

**Key takeaway:** Menu benchmarks isolate VSync/present overhead (`FIFO` stalls vs `Mailbox`), while in-world testing with `Lights` must use `/adamantine bench 300` to capture real `RenderTarget2D` and iGPU cost. Use `./scripts/bench-graphics.sh` (with tModLoader closed) for automated menu A/B and `./scripts/configure-graphics.sh [opengl|vulkan]` (both now include `DOTNET_GCConserveMemory=1`, `DOTNET_GCRetainVM=0`; `vulkan` also enables `FNA3D_VULKAN_PIPELINE_CACHE_FILE_NAME`).

## 7. Real In-World Breakdown (`F7` + `/adamantine status` + `/proc/<pid>`)

Exact `LightingEngine.ProcessArea` mapping verified directly via `Mono.Cecil` on `tModLoader v2026.10.3.1`:
- **`Lighting Phase #1`**: `ExportToMiniMap()` (`0.58 ms`)
- **`Lighting Phase #2`**: `SceneMetrics.ScanAndExportToMain()` (`1.69 ms`)
- **`Lighting Phase #3`**: `ProcessScan` → `TileLightScanner.ExportTo()` via `FastParallel.For` (**`3.28 ms`**, now the largest CPU lighting phase — 57% of `Total Lighting`)
- **`Lighting Phase #4`**: `ProcessBlur` (`UpdateLightDecay` + `ApplyPerFrameLights` + **Adamantine `adm_light_blur`**) + `Present()` (**`0.18 ms`** total; `Blur(179×134)` measured **`avg=198 µs, last=196 µs`** live in-world!)

Live process comparison on `Intel Core Ultra 5 125U` (`balanced`, `Lights` enabled, rain on, zero visual loss):

| Metric | Before (`SustainedLowLatency`, no `glthread`) | **After (`mesa_glthread=true` + `GCConserveMemory=3` + `GCRetainVM=0` + P-core reclaim)** | Change |
| --- | --- | --- | --- |
| `VmSwap` (`zram0`) | `1,011 MB` | **`281 MB`** | **-72%** |
| `VmRSS` | `2,640 MB` | **`2,124 MB`** | **-516 MB** |
| Involuntary ctx switches | `63,937` | **`12,790`** | **-80%** |
| Worker threads trapped on `0-3` | `6` | **`0`** | Fixed |
| `Render #0–#3` peak spikes | `16.6 / 41.3 / 31.8 / 32.8 ms` | **`6.9 / 16.8 / 6.1 / 17.9 ms`** | **2–5× lower** |
| `Update` peak | `25.6 ms` | **`4.15 ms`** | **6.2× lower** |
| Live FPS (`F10`, `Lights` ON + rain) | `38–51 FPS` (`59–67%`) | **`55 FPS` (`81%`)** | **+4–17 FPS** |

Live verified in-world OpenGL vs Vulkan comparison on `Intel Core Ultra 5 125U` + `Intel(R) Graphics (MTL)` (`Mesa 26.3.1`, `1920×1200`, `Lights=True`, Forest night, `DOTNET_GCConserveMemory=1`, `DOTNET_GCRetainVM=0`):

| Backend | Run / Cache | Avg Frametime (FPS) | P50 / P95 / P99 / Max | Spikes (`>25ms`) | `Render #0` avg/peak | `Render #3` avg/peak | `VmRSS` | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Vulkan + Mailbox | Run 1 (cold) | `24.694 ms` (`40.50 FPS`) | `23.84 / 35.78 / 40.41 / 41.84 ms` | `121` | `8.65 / 35.98 ms` | `5.26 / 28.43 ms` | `2,921 MB` | `RGBA8 swapchain unsupported` (5×) |
| Vulkan + Mailbox | Run 2 (warm) | `20.094 ms` (`49.77 FPS`) | `20.13 / 24.41 / 25.59 / 27.41 ms` | `8` | `7.99 / 26.95 ms` | `4.46 / 5.62 ms` | `2,871 MB` | `+986 MB` RAM vs OpenGL |
| **OpenGL + `mesa_glthread`** | Live `PID 311210` | **`61 FPS (100%)`** | `~16.4 ms` locked | — | **`5.10 / 8.31 ms`** | **`2.60 / 5.09 ms`** | **`1,885 MB`** | **Winner (+11–14 FPS, `-986 MB` RAM)** |

Other live verified biomes under OpenGL + `mesa_glthread` (`PID 311210`):
- **Forest surface (`61 FPS / 100%`)**: `Blur(179×134): avg=177 µs, last=175 µs` (`native=3361, fallback=0`) | `P1 MiniMap: avg=0.75 ms, skip=1593` | `P2 Metrics: avg=1.63 ms, skip=754` | `P3 Scan(ST=False): avg=2.18 ms` | `Update: 2.26 ms (peak 4.45 ms)` | `Affinity: Main=P[0-3] Workers=E[4-11] (moved=73)`
- **Sulphurous Sea (`49 FPS / 57%`)**: `Total Lighting: 3.01 ms`, `Water Tiles: 1.10 ms`, iGPU at `1767 / 1850 MHz` (96% max clock).
- **Corruption chasm (`49 FPS / 69%`)**: `Total Lighting: 3.50 ms` (`Phase #3 = 1.27 ms`), `Render #0 peak 36.29 ms`.

**Verdict:** Default restored to `./scripts/configure-graphics.sh opengl`. Optional future checks: run `/adamantine bench 300` in-world under OpenGL to add the exact CSV row alongside Vulkan, and compare `/adamantine scan-st on` vs `off`. See [TROUBLESHOOTING.md](TROUBLESHOOTING.md) for Noctalia screencopy, Steam dual-AppID, and GC spike notes.

## `power-saver` OpenGL Benchmarks (`Lights=False`, `1920×1200`, `adamantine-bench.csv`)

Recorded with `powerprofilesctl = power-saver` (`P[0-3] ~1.1–1.3 GHz`, `E[4-11] ~0.8–1.4 GHz`, `TCPU 55–57 °C`):

| Timestamp | Build / Scene | Avg (`FPS`) | P50 / P95 / P99 / max | Spikes `>25ms` | `RSS` / `Swap` | Key `F7` notes |
| --- | --- | --- | --- | --- | --- | --- |
| `15:37:38` | `98f8c3a` (`E[4-13]`) · Cave | `19.930 ms` (`50.18 FPS`) | `21.30 / 26.01 / 29.36 / 30.21` | `23` | `2,197 / 89 MB` | Pre-`FastBlackSolidCull` & LP-E fix |
| `15:57:59` | `f8e397d` (`E[4-11]`) · Corruption | `20.247 ms` (`49.39 FPS`) | `20.65 / 25.86 / 27.55 / 52.58` | `36` | `2,279 / 0 MB` | Clean `Swap=0 MB` |
| `16:07:19` | `f8e397d` (`E[4-11]`) · Ice (run 1) | **`19.071 ms` (`52.44 FPS`)** | **`19.23 / 22.47 / 27.23 / 44.50`** | **`4`** | `2,041 / 353 MB` | `Solid=4.97`, `Bg=5.23`, `P2=5.33`, `P3=5.43` |
| `16:08:00` | `f8e397d` (`E[4-11]`) · Ice (run 2) | `21.978 ms` (`45.50 FPS`) | `21.99 / 25.00 / 39.68 / 65.87` | `14` | `2,039 / 343 MB` | Overlapped background `verify.sh` |
| `16:16:53` | `f8e397d` (`E[4-11]`) · **Glowing Mushroom** | `23.425 ms` (`42.69 FPS`) | `21.96 / 32.17 / 38.57 / 56.13` | `82` | `2,067 / 307 MB` | `Solid=13.19 ms` (`66%` of Render `19.89`), `Bg=4.22`, `Water=1.24`, `P1=0.01`, `P2=0.01`, `P3=5.25` (`89%` of Lighting `5.90`), `P4=0.64`, `Render #0/#1/#2/#3 = 21.40/6.43/14.02/14.00 ms`; note: still pre-`d75be39` (`FastBackgroundCull` / `LightMapAccess` cache inactive) and overlapped background `cargo test` |
| `16:24:05` | `7e35f01` (`E[4-11]`) · Cave (`PID 419586`) | `20.934 ms` (`47.77 FPS`) | `20.76 / 26.91 / 53.77 / 151.19` | `77` | `2,358 / 4 MB` | **`Total Render=11.92 ms`** (record cave: `Solid=5.48`, `Bg=3.99`, `Walls=0.71`, `Water=1.00`, `Black=0.00`); `P4=0.63 ms` (portable AVX2 matches native); `46–52 °C`; caught **`P1=1.18 + P2=6.65` firing on the exact same frame (`Total Lighting=13.75 ms`, `25.67 ms` spike)** → fixed via P1/P2 stagger in `FastScanSystem` |
| `20:21:43` | **`1848049` · `balanced` · Cave (1000 frames)** | **`16.941 ms` (`59.03 FPS`)** | **`16.73 / 21.15 / 40.96 / 60.38`** | **`17` (1.7%)** | `2,152 / 340 MB` | **`Phase #3=0.75 ms` (`7×` drop from `5.25 ms`!)**, `Phase #4=0.47 ms`, **`Total Lighting=1.23 ms`**, **`Total Render=8.28 ms`** (`Solid=3.78`, `Bg=3.02`, `Walls=0.29`, `Water=0.74`) |
| `20:24:26` | **`1848049` · `power-saver` · Forest (1000 frames)** | `20.315 ms` (`49.22 FPS`) | `20.15 / 24.52 / 41.19 / 119.65` | `37` (3.7%) | `1,935 / 531 MB` | `43–45 °C`; **`Total Render=7.68 ms`**, `P1=1.39` / `P2=0.01` (**stagger verified live!**); **`Phase #3=4.15 ms`** because surface (`y <= worldSurface`) was outside underground zero-skip → added IL-verified surface sky + opaque solid fast-path |
| `20:40:41` | **`86857e0` · `balanced` · Forest (1800 frames)** | **`17.023 ms` (`58.74 FPS`)** | **`16.77 / 20.43 / 41.29 / 93.26`** | **`29` (1.6%)** | `2,047 / 222 MB` | **`44–47 °C`** (`balanced`, still cool!); live **`61 FPS (100%)`**; **`Phase #3=0.83 ms`** (**`5.0×` drop** with surface fast-path `c4c6421`), `Total Lighting=2.53 ms`, **`Total Render=6.71 ms`**, `P1=1.11 / P2=0.00`, `Update=4.97/7.70 ms` |
| `00:03:26` | **`61395c1` · `balanced` · Forest night (`PID 493781`, 1000f)** | **`16.669 ms` (`59.99 FPS`)** | **`16.65 / 17.83 / 19.04 / 44.07`** | **`5` (0.5%)** | `1,854 / 248 MB` | **`GC=(6,3,0)`**, live **`60 (459) (100%)`**; **`Total Render=2.33 ms`** (`Solid=1.20`, `Misc=0.42`, `Walls=0.15`, `Bg=0.01`, `Water=0.02`, `Black=0.53`), **`Total Lighting=0.96 ms`** (`P1=0.39`, `P2=0.00`, `P3=0.39`, `P4=0.18`), `Update=2.76/5.22 ms`, `Render #0-#3=3.94/2.29/2.78/2.43 ms` (peaks `16.13/12.25/16.28/30.14`); **zero `InvalidProgramException` / zero Adamantine WARNs** |
| `00:04:36` | **`61395c1` · `power-saver` · Corruption surface night (`PID 493781`, 1000f)** | **`17.842 ms` (`56.05 FPS`)** | **`16.35 / 23.89 / 38.29 / 77.11`** | **`26` (2.6%)** | `1,864 / 240 MB` | **`GC=(4,1,0)`**, live **`55 (545) (90%)`**; `P50` under 16.67 ms even in `power-saver`! `Total Render=6.71 ms` (`Solid=3.70`, `Black=1.45`, `Walls=0.92`, `Misc=0.55`, `Water=0.06`, `Bg=0.04`), **`Total Lighting=2.01 ms`** (`P1=0.01`, `P2=0.00`, `P3=1.35`, `P4=0.64`), `Update=6.55/34.12 ms`, `Render #0-#3=12.56/7.29/7.38/6.35 ms` (peaks `15.44/27.35/40.71/15.04`) |
| `00:05:23` | **`61395c1` · `power-saver` · Dark cave shaft (`PID 493781`, 1000f)** | `20.213 ms` (`49.47 FPS`) | `19.35 / 26.43 / 33.18 / 183.56` | `70` (7.0%) | `1,871 / 238 MB` | **`GC=(5,2,0)`**, live **`50 (485) (62%)`**; **Lighting solved (`Total=2.63 ms`: `P1=0.98`, `P2=0.00`, `P3=1.00`, `P4=0.65`)**; **sole barrier is `Total Render=13.70 ms`** (`Solid=5.75`, **`Bg=4.96`**, `Walls=1.60`, `Water=0.71`, `Misc=0.68`, `Black=0.00`) + `Update=6.97/9.75 ms`, `Render #0-#3=12.11/7.65/8.13/11.78 ms` (peaks `14.85/13.36/11.05/21.26`); `183.56 ms` outlier likely swap/RAM pressure (`13/15 GiB` used) |
| `09:36:48` | **`6ca5b9a` · `power-saver` · Corruption cave combat (`PID 582678`, 1000f)** | **`18.998 ms` (`52.64 FPS`)** | **`18.84 / 23.52 / 47.72 / 188.18`** | **`42` (4.2%)** | `2,039 / 553 MB` | **`GC=(5,1,0)`**, `TCPU=53 °C`, live **`46 (452) (47%)`**; **`Total Lighting=1.73 ms`** (`P1=0.00`, `P2=0.01`, `P3=1.19`, **`P4=0.52`**), `Black=0.26 ms`, **`Total Render=15.40 ms`** (`Solid=6.56`, **`Bg=4.88`**, `Walls=2.02`, `Water=0.93`, `Misc=0.75`), `Update=6.85/39.89 ms`, `Render #0-#3=13.51/7.94/7.96/13.34 ms` (peaks `16.16/52.52/11.74/20.31`); `client.log` exposed **`CalamityMod` `FancyTileMergeGlobalTile.PostDraw` disabling `TileDrawIlCull`** + 10 `AmbiguousMatchException`s in `FastScanSystem`; external swap jumped to `4.9/31 GiB` (`1.9 GiB` available RAM) driving `P99/max` spikes |
| `09:46:17` | **`6ca5b9a` · `power-saver` · Jungle surface night (`PID 582678`, 1000f)** | **`17.195 ms` (`58.16 FPS`)** | **`16.70 / 19.86 / 36.74 / 88.98`** | **`16` (1.6%)** | `2,249 / 439 MB` | **`GC=(4,1,0)`**, live **`55 (452) (80%)`**; **`Total Lighting=1.96 ms`** (`P1=0.01`, `P2=0.00`, `P3=1.33`, `P4=0.62`), **`Total Render=6.71 ms`** (`Solid=3.58`, `Water=0.92`, `Misc=0.83`, `Walls=0.74`, `Black=0.58`, `Bg=0.06`), `Update=7.64/10.56 ms`, `Render #0 peak=72.24 ms` (swap) |
| `09:50:15` | **`6ca5b9a` · `power-saver` · Surface (`PID 582678`, 1800f)** | **`16.821 ms` (`59.45 FPS`)** | **`16.68 / 19.16 / 21.11 / 78.83`** | **`15` (0.8%)** | `2,292 / 413 MB` | `GC=(7,2,0)`; nearly locked `59.99 FPS` in `power-saver` even on `6ca5b9a` (pre-`c1ef710`) |
| `09:57:42` | **`6ca5b9a` · `power-saver` · Sulphurous Sea / Abyss (`PID 582678`, 1000f)** | `27.823 ms` (`35.94 FPS`) | `25.72 / 38.44 / 41.15 / 261.06` | `562` (56.2%) | `2,158 / 326 MB` | `GC=(9,2,1)`, live `32 (9446) (0%)`; **`Total Render=31.71 ms`** (**`Water=8.18`**, **`Walls=8.20`**, **`Bg=8.23`**, `Solid=6.19`, `Misc=0.69`, `Black=0.22`), **`Total Lighting=6.13 ms`** (**`P3=5.49`**, `P4=0.63`, `P1=0.00`, `P2=0.01`), `Update=7.18/10.97 ms`, `Render #0-#3=13.09/22.29/17.01/28.67 ms` (peaks `20.29/23.76/27.61/49.70`); exposed 4 Sulphurous/Abyss bottlenecks (note: overlapped `dotnet fsi` inspections too) |
| `10:20:30` | **`0fa5698` · `power-saver` · Sulphurous Sea / Abyss (`PID 599411`, 1000f)** | `25.932 ms` (`38.56 FPS`) | `24.34 / 33.59 / 49.71 / 273.27` | `437` (43.7%) | `2,536 / 14 MB` | `GC=(8,4,0)`, clean `Swap=14 MB`, **zero Adamantine WARNs/exceptions** (`FancyTileMergeGlobalTile.PostDraw` whitelisted, `7 emissive water styles preserved`); **`client.log` caught `HEROsMod.LightHackGlobalWall.ModifyLight` silently disabling 100% of `Phase #3` zero-light skip!** (fixed in Phase 3.14; note: uploaded screenshot was accidentally re-pasted from `09:57:42`, awaiting fresh `F7` + `/adamantine status`) |
| `10:24:52` | **`0fa5698` · `power-saver` · Underworld / Brimstone Crag + Yharon + Eidolon Wyrm (`PID 599411`, 1800f)** | `22.941 ms` (`43.59 FPS`) | `19.94 / 43.76 / 55.24 / 262.53` | `344` (19.1%) | `1,766 / 677 MB` | `GC=(12,4,0)`, live `43 (19394) (23%)`; `Total Render=11.55 ms` (`Solid=8.49`, `Walls=1.16`, `Black=0.62`, `Water=0.60`, `Misc=0.58`, `Bg=0.10`), `Total Lighting=5.69 ms` (`P3=5.05`, `P4=0.64`, `P1=0.00`, `P2=0.00`), `Render #0-#3=16.50/12.47/8.43/7.08 ms`, `Update=7.82/33.20 ms`; **still pre-`0902f61`** (`HEROsMod` blocked zero-skip + no modded wall/solid culls) and external swap `6.0 GiB` (`677 MB` on tML, `2.2 GiB` available RAM) drove `P95/P99/max`; inspired IL-verified Underworld open-air `ApplyHellLight` fast-path (`HellAir 9/9`) |

**Mushroom biome finding:** On lit open caverns (`RGB != 0` on almost all visible tiles + `MushroomGrass` light-emitting), `Solid Tiles` rose from `4.97 ms` (dark Ice) to **`13.19 ms`** (`2.65×`). `FastBlackSolidCullSystem` now checks `Lighting.GetColor(x, y)` **before** reading the 4 cardinal neighbors so lit Mud/Stone blocks skip 4 extra `Tilemap` lookups per tile. Re-test after restarting tModLoader into the latest build (`>= d75be39` + portable AVX2).

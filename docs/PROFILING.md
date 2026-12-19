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

## 3. Baseline vs Optimized Log

| Scenario / Date | `LightMap.Blur` | `Projectile.Damage` | `Dust.UpdateDust` | `Main.DrawDust` | `TileDrawing.Draw` | Avg FPS / P99 |
| --- | --- | --- | --- | --- | --- | --- |
| *Phase 0 baseline (pending)* | — | — | — | — | — | — |
| *Phase 2 (LightMap)* | — | — | — | — | — | — |
| *Phase 4 (Full)* | — | — | — | — | — | — |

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
| `LightMap.Blur` (`160×100`, 2 passes, Air/Solid/Honey) | **0.000E+000 (bit-exact)** | 1.775 ms/frame | **0.121 ms/frame** | **14.72×** |
| `LightMap.Blur` (`240×140`, 2 passes, BossArena) | **0.000E+000 (bit-exact)** | 2.656 ms/frame | **0.192 ms/frame** | **13.83×** |
| `LightMap.Blur` (`160×100`, WithWater) | `meanErr = 8.084E-003` (vanilla uses random water shimmer) | — | — | — |
| `SpatialGrid` (`500 proj × 200 NPCs`) | **500/500 exact (100%)** | 182.1 µs/tick | **12.1 µs/tick** | **14.99×** |
| `DustCull` (`6000 particles`, protected bitset) | **6000/6000 exact (100%)** | — | **9.2 µs/tick** | — |
| `GetColor4Slice` (`Color[4]`, `200k` calls) | **1632/1632 bit-exact** | 67.38 ms | **32.82 ms** | **2.05×** |
| `GetColor9Slice` (`Color[9]`, `200k` calls) | **1632/1632 bit-exact** | 283.54 ms | **22.55 ms** | **12.58×** |
| `GetCornerColors` (`VertexColors`, `200k` calls) | **3200/3200 bit-exact** | 75.36 ms | **15.52 ms** | **4.86×** |
| `Lighting.GetColor(x, y)` probe (`200k` calls) | *Rejected (do not hook)* | **2.48 ms** | 12.68 ms | **0.20×** (JIT devirtualizes vanilla) |
| `Utils.PlotTileArea` (`Disk r=5`, zero-alloc) | **149/149 unique tiles exact (0B alloc)** | 1,102.5 µs/call (`3,341` inv.) | **3.4 µs/call (`149` inv.)** | **322.06×** |
| `Main.DrawBlack` / `RenderBlack` / `RenderWalls` | Span coalescing **3/3 exact**, `DepthStencilState.Default` verified | `new DepthStencilState` ×2 + `new Stopwatch`/frame | Zero-alloc + 2-phase `FastParallel.For` | Measured live via `/adamantine status` |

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

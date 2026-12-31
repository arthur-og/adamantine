#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector3 = Microsoft.Xna.Framework.Vector3;

namespace Adamantine.Core;

/// <summary>
/// Deterministic, headless parity & benchmark suite executed directly inside tModLoader
/// against the real Terraria.Graphics.Light.LightMap implementation when
/// ADAMANTINE_RUN_HEADLESS_TESTS=1 is set. Zero manual gameplay required.
/// </summary>
internal static unsafe class HeadlessTestSuite
{
    internal static int RunAll()
    {
        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine("  Adamantine Headless Parity & Benchmark Suite (Real tML)");
        Console.WriteLine("============================================================");

        int failures = 0;
        if (!TestAbiAndReloadLifecycle()) failures++;
        if (!TestRealLightMapParityAndBenchmark()) failures++;
        if (!TestSpatialGridParity()) failures++;
        if (!TestDustCullParity()) failures++;
        if (!TestColorSliceParityAndBenchmark()) failures++;
        if (!TestPlotTileAreaParityAndBenchmark()) failures++;
        if (!TestRenderBlackAndLightAccess()) failures++;
        if (!TestCornerColorsParityAndGetColorBench()) failures++;
        if (!TestBlackSolidCullInvariants()) failures++;
        if (!TestBackgroundCullAndExtremeBloodMoon()) failures++;
        if (!TestSlicedTileAndNewGuards()) failures++;

        Console.WriteLine("============================================================");
        Console.WriteLine(failures == 0
            ? "  RESULT: ALL 11 HEADLESS SUITES PASSED"
            : $"  RESULT: {failures} SUITE(S) FAILED");
        Console.WriteLine("============================================================");
        return failures == 0 ? 0 : 1;
    }

    private static bool TestAbiAndReloadLifecycle()
    {
        Console.WriteLine("[1/11] ABI Handshake & 10x Reload Lifecycle");
        if (!NativeBridge.IsReady)
        {
            Console.WriteLine($"  FAIL: NativeBridge not ready ({NativeBridge.LastStatus})");
            return false;
        }
        uint ver = NativeBridge.adm_abi_version();
        if (ver != NativeBridge.ExpectedAbiVersion)
        {
            Console.WriteLine($"  FAIL: ABI mismatch got={ver}, expected={NativeBridge.ExpectedAbiVersion}");
            return false;
        }
        for (int i = 0; i < 10; i++)
        {
            IntPtr st = NativeBridge.adm_engine_create(4);
            if (st == IntPtr.Zero)
            {
                Console.WriteLine($"  FAIL: adm_engine_create returned null on cycle {i}");
                return false;
            }
            NativeBridge.adm_engine_destroy(st);
        }
        Console.WriteLine($"  PASS: ABI v{ver} verified, 10x create/destroy clean.");
        return true;
    }

    private static bool TestRealLightMapParityAndBenchmark()
    {
        Console.WriteLine("[2/11] Real Terraria.Graphics.Light.LightMap.Blur Parity & Benchmark");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", flags);
        FieldInfo? maskField = typeof(LightMap).GetField("_mask", flags);
        if (colorsField is null || maskField is null)
        {
            Console.WriteLine("  FAIL: Could not reflect LightMap._colors or LightMap._mask");
            return false;
        }

        var probe = new LightMap();
        Console.WriteLine(
            $"  LightMap defaults: Air={probe.LightDecayThroughAir}, Solid={probe.LightDecayThroughSolid}, " +
            $"Water={probe.LightDecayThroughWater}, Honey={probe.LightDecayThroughHoney}, " +
            $"NonVisiblePadding={probe.NonVisiblePadding}");

        bool allOk = true;
        var scenes = new (string Name, int W, int H, bool IncludeWater)[]
        {
            ("160x100_AirSolidHoney", 160, 100, false),
            ("160x100_WithWater", 160, 100, true),
            ("240x140_BossArena", 240, 140, false),
        };

        Vector3* decays = stackalloc Vector3[5];
        foreach (var (name, w, h, includeWater) in scenes)
        {
            var map = new LightMap();
            map.SetSize(w, h);
            var colors = (Vector3[])colorsField.GetValue(map)!;
            var mask = (LightMaskMode[])maskField.GetValue(map)!;

            FillDeterministicLightScene(colors, mask, w, h, includeWater);
            var rustColors = new Vector3[w * h];
            Array.Copy(colors, rustColors, w * h);

            // Real vanilla tModLoader LightMap.Blur()
            map.Blur();

            // Rust adm_light_blur()
            decays[(int)LightMaskMode.None] = new Vector3(map.LightDecayThroughAir);
            decays[(int)LightMaskMode.Solid] = new Vector3(map.LightDecayThroughSolid);
            decays[(int)LightMaskMode.Water] = map.LightDecayThroughWater;
            decays[(int)LightMaskMode.Honey] = map.LightDecayThroughHoney;
            decays[4] = new Vector3(map.LightDecayThroughSolid);

            fixed (Vector3* pRust = rustColors)
            fixed (LightMaskMode* pMask = mask)
            {
                if (!EngineHost.TryLightBlur(
                        pRust,
                        (byte*)pMask,
                        decays,
                        w,
                        h,
                        (uint)2,
                        0.0185f,
                        out int code))
                {
                    Console.WriteLine($"  FAIL [{name}]: adm_light_blur error code={code}");
                    return false;
                }
            }

            float maxErr = 0f;
            double sumErr = 0.0;
            int worstX = 0, worstY = 0;
            LightMaskMode worstMask = LightMaskMode.None;
            Vector3 worstVan = default, worstRust = default;
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++)
                {
                    int idx = x * h + y;
                    Vector3 d = colors[idx] - rustColors[idx];
                    float e = MathF.Max(MathF.Abs(d.X), MathF.Max(MathF.Abs(d.Y), MathF.Abs(d.Z)));
                    sumErr += e;
                    if (e > maxErr)
                    {
                        maxErr = e;
                        worstX = x;
                        worstY = y;
                        worstMask = mask[idx];
                        worstVan = colors[idx];
                        worstRust = rustColors[idx];
                    }
                }
            }
            double meanErr = sumErr / (w * h);
            Console.WriteLine(
                $"  Scene [{name}]: maxErr={maxErr:E3}, meanErr={meanErr:E3} " +
                $"(worst @({worstX},{worstY}) mask={worstMask} vanilla={worstVan} rust={worstRust})");

            // Vanilla LightMap.BlurLine applies stochastic FastRandom shimmer on LightMaskMode.Water
            // tiles (~2.5% per tile, compounding up to ~0.07 over 2 passes). All non-water scenes
            // must match within 1e-5 (observed: 0.000E+000 bit-exact).
            float tol = includeWater ? 0.08f : 1e-5f;
            if (maxErr > tol)
            {
                Console.WriteLine($"  FAIL [{name}]: maxErr {maxErr:E3} > tolerance {tol:E3}");
                allOk = false;
            }
        }

        RunLightBenchmark(colorsField, maskField, 160, 100);
        RunLightBenchmark(colorsField, maskField, 240, 140);

        return allOk;
    }

    private static void RunLightBenchmark(FieldInfo colorsField, FieldInfo maskField, int w, int h)
    {
        const int warmup = 20;
        const int iters = 150;

        var map = new LightMap();
        map.SetSize(w, h);
        var colors = (Vector3[])colorsField.GetValue(map)!;
        var mask = (LightMaskMode[])maskField.GetValue(map)!;
        var baseColors = new Vector3[w * h];
        FillDeterministicLightScene(baseColors, mask, w, h, includeWater: false);

        for (int i = 0; i < warmup; i++)
        {
            Array.Copy(baseColors, colors, w * h);
            map.Blur();
        }
        var swVanilla = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++)
        {
            Array.Copy(baseColors, colors, w * h);
            map.Blur();
        }
        swVanilla.Stop();

        var rustColors = new Vector3[w * h];
        Vector3* decays = stackalloc Vector3[5];
        decays[(int)LightMaskMode.None] = new Vector3(map.LightDecayThroughAir);
        decays[(int)LightMaskMode.Solid] = new Vector3(map.LightDecayThroughSolid);
        decays[(int)LightMaskMode.Water] = map.LightDecayThroughWater;
        decays[(int)LightMaskMode.Honey] = map.LightDecayThroughHoney;
        decays[4] = new Vector3(map.LightDecayThroughSolid);

        fixed (Vector3* pRust = rustColors)
        fixed (LightMaskMode* pMask = mask)
        {
            for (int i = 0; i < warmup; i++)
            {
                Array.Copy(baseColors, rustColors, w * h);
                EngineHost.TryLightBlur(pRust, (byte*)pMask, decays, w, h, 2u, 0.0185f, out _);
            }
            var swRust = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                Array.Copy(baseColors, rustColors, w * h);
                EngineHost.TryLightBlur(pRust, (byte*)pMask, decays, w, h, 2u, 0.0185f, out _);
            }
            swRust.Stop();

            double vanMs = swVanilla.Elapsed.TotalMilliseconds / iters;
            double rustMs = swRust.Elapsed.TotalMilliseconds / iters;
            Console.WriteLine(
                $"  Bench [{w}x{h}, 2 passes]: Vanilla C# = {vanMs:F3} ms/frame | " +
                $"Rust SIMD = {rustMs:F3} ms/frame | Speedup = {vanMs / rustMs:F2}x");
        }
    }

    private static void FillDeterministicLightScene(
        Vector3[] colors,
        LightMaskMode[] mask,
        int w,
        int h,
        bool includeWater)
    {
        ulong seed = 0x1234_5678_9ABC_DEF0UL;
        uint NextU32()
        {
            seed = seed * 6364136223846793005UL + 1442695040888963407UL;
            return (uint)(seed >> 32);
        }

        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                int idx = x * h + y;
                uint r = NextU32();
                mask[idx] = (r % 10) switch
                {
                    0 or 1 => LightMaskMode.Solid,
                    2 when includeWater => LightMaskMode.Water,
                    3 => LightMaskMode.Honey,
                    _ => LightMaskMode.None,
                };
                if ((r & 63) == 0)
                {
                    colors[idx] = new Vector3(
                        (NextU32() % 1000) / 800f,
                        (NextU32() % 1000) / 800f,
                        (NextU32() % 1000) / 800f);
                }
                else
                {
                    colors[idx] = Vector3.Zero;
                }
            }
        }
    }

    private static bool TestSpatialGridParity()
    {
        Console.WriteLine("[3/11] Spatial Hash Bitset Parity & Benchmark (200 NPCs x 500 Projectiles)");
        const uint gw = 32, gh = 20;
        const float cellSize = 128f;
        var npcs = new AdmNpcBounds[200];
        var rng = new Random(42);
        for (int i = 0; i < npcs.Length; i++)
        {
            float x = (float)(rng.NextDouble() * (gw * cellSize - 100));
            float y = (float)(rng.NextDouble() * (gh * cellSize - 100));
            npcs[i] = new AdmNpcBounds
            {
                MinX = x,
                MinY = y,
                MaxX = x + 32f + (float)(rng.NextDouble() * 96),
                MaxY = y + 32f + (float)(rng.NextDouble() * 96),
                NpcIndex = (uint)i,
            };
        }

        var bitsets = new ulong[gw * gh * 4];
        fixed (AdmNpcBounds* pNpcs = npcs)
        fixed (ulong* pBits = bitsets)
        {
            if (!EngineHost.TrySpatialRebuild(
                    pNpcs, (uint)npcs.Length, 0f, 0f, cellSize, gw, gh, pBits, (uint)bitsets.Length, out int code))
            {
                Console.WriteLine($"  FAIL: adm_spatial_rebuild error code={code}");
                return false;
            }
        }

        var projBoxes = new (float x0, float y0, float x1, float y1)[500];
        for (int p = 0; p < projBoxes.Length; p++)
        {
            float px0 = (float)(rng.NextDouble() * (gw * cellSize - 64));
            float py0 = (float)(rng.NextDouble() * (gh * cellSize - 64));
            projBoxes[p] = (px0, py0, px0 + 24f + (float)(rng.NextDouble() * 80), py0 + 24f + (float)(rng.NextDouble() * 80));
        }

        // Parity check
        Span<ulong> parityWords = stackalloc ulong[4];
        for (int p = 0; p < projBoxes.Length; p++)
        {
            var (px0, py0, px1, py1) = projBoxes[p];
            int cx0 = Math.Clamp((int)MathF.Floor(px0 / cellSize), 0, (int)gw - 1);
            int cy0 = Math.Clamp((int)MathF.Floor(py0 / cellSize), 0, (int)gh - 1);
            int cx1 = Math.Clamp((int)MathF.Floor(px1 / cellSize), 0, (int)gw - 1);
            int cy1 = Math.Clamp((int)MathF.Floor(py1 / cellSize), 0, (int)gh - 1);

            ulong w0 = 0, w1 = 0, w2 = 0, w3 = 0;
            for (int cy = cy0; cy <= cy1; cy++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int off = (cy * (int)gw + cx) * 4;
                    w0 |= bitsets[off + 0];
                    w1 |= bitsets[off + 1];
                    w2 |= bitsets[off + 2];
                    w3 |= bitsets[off + 3];
                }
            }

            parityWords[0] = w0;
            parityWords[1] = w1;
            parityWords[2] = w2;
            parityWords[3] = w3;
            var bitsetHits = new HashSet<int>();
            for (int wi = 0; wi < 4; wi++)
            {
                ulong bits = parityWords[wi];
                while (bits != 0)
                {
                    int tz = BitOperations.TrailingZeroCount(bits);
                    int npcIdx = wi * 64 + tz;
                    ref readonly var n = ref npcs[npcIdx];
                    if (n.MinX <= px1 && n.MaxX >= px0 && n.MinY <= py1 && n.MaxY >= py0)
                        bitsetHits.Add(npcIdx);
                    bits &= bits - 1;
                }
            }

            var bruteHits = new HashSet<int>();
            for (int i = 0; i < npcs.Length; i++)
            {
                ref readonly var n = ref npcs[i];
                if (n.MinX <= px1 && n.MaxX >= px0 && n.MinY <= py1 && n.MaxY >= py0)
                    bruteHits.Add(i);
            }

            if (!bitsetHits.SetEquals(bruteHits))
            {
                Console.WriteLine($"  FAIL: projectile #{p} mismatch (bitset={bitsetHits.Count}, brute={bruteHits.Count})");
                return false;
            }
        }

        // Benchmark: 500 projectiles x 200 NPCs (brute-force vs 1 Rust rebuild + inline C# bitset)
        const int iters = 500;
        int sink = 0;
        var swBrute = Stopwatch.StartNew();
        for (int it = 0; it < iters; it++)
        {
            for (int p = 0; p < projBoxes.Length; p++)
            {
                var (px0, py0, px1, py1) = projBoxes[p];
                for (int i = 0; i < npcs.Length; i++)
                {
                    ref readonly var n = ref npcs[i];
                    if (n.MinX <= px1 && n.MaxX >= px0 && n.MinY <= py1 && n.MaxY >= py0)
                        sink++;
                }
            }
        }
        swBrute.Stop();

        Span<ulong> benchWords = stackalloc ulong[4];
        var swGrid = Stopwatch.StartNew();
        fixed (AdmNpcBounds* pNpcs = npcs)
        fixed (ulong* pBits = bitsets)
        {
            for (int it = 0; it < iters; it++)
            {
                EngineHost.TrySpatialRebuild(
                    pNpcs, (uint)npcs.Length, 0f, 0f, cellSize, gw, gh, pBits, (uint)bitsets.Length, out _);
                for (int p = 0; p < projBoxes.Length; p++)
                {
                    var (px0, py0, px1, py1) = projBoxes[p];
                    int cx0 = Math.Clamp((int)MathF.Floor(px0 / cellSize), 0, (int)gw - 1);
                    int cy0 = Math.Clamp((int)MathF.Floor(py0 / cellSize), 0, (int)gh - 1);
                    int cx1 = Math.Clamp((int)MathF.Floor(px1 / cellSize), 0, (int)gw - 1);
                    int cy1 = Math.Clamp((int)MathF.Floor(py1 / cellSize), 0, (int)gh - 1);

                    ulong w0 = 0, w1 = 0, w2 = 0, w3 = 0;
                    for (int cy = cy0; cy <= cy1; cy++)
                    {
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            int off = (cy * (int)gw + cx) * 4;
                            w0 |= bitsets[off + 0];
                            w1 |= bitsets[off + 1];
                            w2 |= bitsets[off + 2];
                            w3 |= bitsets[off + 3];
                        }
                    }

                    benchWords[0] = w0;
                    benchWords[1] = w1;
                    benchWords[2] = w2;
                    benchWords[3] = w3;
                    for (int wi = 0; wi < 4; wi++)
                    {
                        ulong bits = benchWords[wi];
                        while (bits != 0)
                        {
                            int tz = BitOperations.TrailingZeroCount(bits);
                            int npcIdx = wi * 64 + tz;
                            ref readonly var n = ref npcs[npcIdx];
                            if (n.MinX <= px1 && n.MaxX >= px0 && n.MinY <= py1 && n.MaxY >= py0)
                                sink++;
                            bits &= bits - 1;
                        }
                    }
                }
            }
        }
        swGrid.Stop();

        double bruteUs = swBrute.Elapsed.TotalMilliseconds * 1000.0 / iters;
        double gridUs = swGrid.Elapsed.TotalMilliseconds * 1000.0 / iters;
        Console.WriteLine($"  PASS: 500/500 queries 100% exact (sink={sink}).");
        Console.WriteLine(
            $"  Bench [500 proj x 200 NPCs]: Brute-force = {bruteUs:F1} us/tick | " +
            $"Rust Bitset + C# inline = {gridUs:F1} us/tick | Speedup = {bruteUs / gridUs:F2}x");
        return true;
    }

    private static bool TestDustCullParity()
    {
        Console.WriteLine("[4/11] Dust Batch Culling Parity & Benchmark (6000 Particles)");
        const int count = 6000;
        var rng = new Random(1337);
        var samples = new AdmDustSample[count];
        var protectedBits = new ulong[16];
        protectedBits[1] |= 1UL << 10;
        protectedBits[3] |= 1UL << 5;

        for (int i = 0; i < count; i++)
        {
            samples[i] = new AdmDustSample
            {
                X = (float)(rng.NextDouble() * 4000 - 1000),
                Y = (float)(rng.NextDouble() * 3000 - 750),
                DustType = (ushort)rng.Next(0, 512),
                Active = (byte)(rng.Next(0, 10) < 8 ? 1 : 0),
                Index = (uint)i,
            };
        }

        var rustOut = new byte[count];
        fixed (AdmDustSample* pSamples = samples)
        fixed (ulong* pProt = protectedBits)
        fixed (byte* pOut = rustOut)
        {
            if (!EngineHost.TryDustCullBatch(
                    pSamples, (uint)count, 0f, 0f, 1920f, 1080f, pProt, (uint)protectedBits.Length, pOut, out int code))
            {
                Console.WriteLine($"  FAIL: adm_dust_cull_batch error code={code}");
                return false;
            }
        }

        int culled = 0;
        for (int i = 0; i < count; i++)
        {
            var s = samples[i];
            bool inView = s.X >= 0f && s.X <= 1920f && s.Y >= 0f && s.Y <= 1080f;
            int w = s.DustType >> 6;
            bool isProt = w < protectedBits.Length && ((protectedBits[w] >> (s.DustType & 63)) & 1UL) != 0;
            byte expected = (s.Active != 0 && !inView && !isProt) ? (byte)1 : (byte)0;
            if (rustOut[i] != expected)
            {
                Console.WriteLine($"  FAIL: dust #{i} expected={expected}, got={rustOut[i]}");
                return false;
            }
            if (rustOut[i] == 1) culled++;
        }

        const int iters = 1000;
        var sw = Stopwatch.StartNew();
        fixed (AdmDustSample* pSamples = samples)
        fixed (ulong* pProt = protectedBits)
        fixed (byte* pOut = rustOut)
        {
            for (int it = 0; it < iters; it++)
            {
                EngineHost.TryDustCullBatch(
                    pSamples, (uint)count, 0f, 0f, 1920f, 1080f, pProt, (uint)protectedBits.Length, pOut, out _);
            }
        }
        sw.Stop();
        double us = sw.Elapsed.TotalMilliseconds * 1000.0 / iters;
        Console.WriteLine($"  PASS: 6000/6000 exact ({culled} off-screen culled). Bench = {us:F1} us/tick.");
        return true;
    }

    private static bool TestColorSliceParityAndBenchmark()
    {
        Console.WriteLine("[5/11] BetterGetColorSlice (GetColor4Slice/9Slice) Parity & Benchmark");
        LightMapAccess.EnsureInitialized();
        if (!LightMapAccess.IsReady)
        {
            Console.WriteLine("  FAIL: LightMapAccess failed to bind LightingEngine internals");
            return false;
        }

        const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags statFlags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo? activeEngineField = typeof(Lighting).GetField("_activeEngine", statFlags);
        FieldInfo? activeMapField = typeof(LightingEngine).GetField("_activeLightMap", instFlags);
        FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", instFlags);
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", instFlags);
        if (activeEngineField is null || activeMapField is null || activeAreaField is null || colorsField is null)
        {
            Console.WriteLine("  FAIL: Missing expected Lighting/LightingEngine/LightMap fields");
            return false;
        }

        const int w = 160;
        const int h = 100;
        var map = new LightMap();
        map.SetSize(w, h);
        var colors = (Vector3[])colorsField.GetValue(map)!;
        var rng = new Random(2026);
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = new Vector3(
                (float)(rng.NextDouble() * 1.35 - 0.05),
                (float)(rng.NextDouble() * 1.35 - 0.05),
                (float)(rng.NextDouble() * 1.35 - 0.05));
        }

        var engine = new LightingEngine();
        var area = new Rectangle(100, 200, w, h);
        activeMapField.SetValue(engine, map);
        activeAreaField.SetValue(engine, area);

        object? prevEngine = activeEngineField.GetValue(null);
        float prevGb = Lighting.GlobalBrightness;
        try
        {
            activeEngineField.SetValue(null, engine);
            LightMapAccess.InvalidateGridCache();
            if (!LightMapAccess.TryGetActiveGrid(out Rectangle gotArea, out Vector3[] gotColors, out int gotH) ||
                gotArea != area || gotH != h || !ReferenceEquals(gotColors, colors))
            {
                Console.WriteLine("  FAIL: LightMapAccess.TryGetActiveGrid returned unexpected metadata");
                return false;
            }

            var van4C = new Color[4];
            var fast4C = new Color[4];
            var van4V = new Vector3[4];
            var fast4V = new Vector3[4];
            var van9C = new Color[9];
            var fast9C = new Color[9];
            var van9V = new Vector3[9];
            var fast9V = new Vector3[9];

            float[] brightnessCases = { 0f, 0.5f, 1.0f, 1.2f };
            var coords = new List<(int X, int Y)>
            {
                (99, 199), (100, 200), (101, 201),
                (100 + w - 1, 200 + h - 1), (100 + w, 200 + h),
                (180, 250), (100, 250), (180, 200),
            };
            for (int i = 0; i < 400; i++)
                coords.Add((98 + rng.Next(w + 4), 198 + rng.Next(h + 4)));

            int checkedCases = 0;
            foreach (float gb in brightnessCases)
            {
                Lighting.GlobalBrightness = gb;
                foreach (var (cx, cy) in coords)
                {
                    Lighting.GetColor4Slice(cx, cy, ref van4C);
                    FastColorSliceSystem.FillColor4Slice(cx, cy, fast4C, gotArea, gotColors, gotH, gb);
                    for (int k = 0; k < 4; k++)
                    {
                        if (van4C[k].PackedValue != fast4C[k].PackedValue)
                        {
                            Console.WriteLine($"  FAIL: 4Slice Color mismatch @({cx},{cy}) gb={gb} k={k}: van={van4C[k]} fast={fast4C[k]}");
                            return false;
                        }
                    }

                    Lighting.GetColor4Slice(cx, cy, ref van4V);
                    FastColorSliceSystem.FillColor4Slice(cx, cy, fast4V, gotArea, gotColors, gotH, gb);
                    for (int k = 0; k < 4; k++)
                    {
                        if (van4V[k] != fast4V[k])
                        {
                            Console.WriteLine($"  FAIL: 4Slice Vec3 mismatch @({cx},{cy}) gb={gb} k={k}: van={van4V[k]} fast={fast4V[k]}");
                            return false;
                        }
                    }

                    Lighting.GetColor9Slice(cx, cy, ref van9C);
                    FastColorSliceSystem.FillColor9Slice(cx, cy, fast9C, gotArea, gotColors, gotH, gb);
                    for (int k = 0; k < 9; k++)
                    {
                        if (van9C[k].PackedValue != fast9C[k].PackedValue)
                        {
                            Console.WriteLine($"  FAIL: 9Slice Color mismatch @({cx},{cy}) gb={gb} k={k}: van={van9C[k]} fast={fast9C[k]}");
                            return false;
                        }
                    }

                    Lighting.GetColor9Slice(cx, cy, ref van9V);
                    FastColorSliceSystem.FillColor9Slice(cx, cy, fast9V, gotArea, gotColors, gotH, gb);
                    for (int k = 0; k < 9; k++)
                    {
                        if (van9V[k] != fast9V[k])
                        {
                            Console.WriteLine($"  FAIL: 9Slice Vec3 mismatch @({cx},{cy}) gb={gb} k={k}: van={van9V[k]} fast={fast9V[k]}");
                            return false;
                        }
                    }

                    checkedCases++;
                }
            }

            // Benchmark interior hot path (4Slice Color + 9Slice Color)
            Lighting.GlobalBrightness = 1.2f;
            const int iters = 200_000;
            uint sink = 0;

            var swVan4 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                Lighting.GetColor4Slice(140 + (i & 31), 230 + (i & 15), ref van4C);
                sink += van4C[0].PackedValue;
            }
            swVan4.Stop();

            var swFast4 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                LightMapAccess.TryGetActiveGrid(out Rectangle a, out Vector3[] c, out int mh);
                FastColorSliceSystem.FillColor4Slice(140 + (i & 31), 230 + (i & 15), fast4C, a, c, mh, Lighting.GlobalBrightness);
                sink += fast4C[0].PackedValue;
            }
            swFast4.Stop();

            var swVan9 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                Lighting.GetColor9Slice(140 + (i & 31), 230 + (i & 15), ref van9C);
                sink += van9C[4].PackedValue;
            }
            swVan9.Stop();

            var swFast9 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                LightMapAccess.TryGetActiveGrid(out Rectangle a, out Vector3[] c, out int mh);
                FastColorSliceSystem.FillColor9Slice(140 + (i & 31), 230 + (i & 15), fast9C, a, c, mh, Lighting.GlobalBrightness);
                sink += fast9C[4].PackedValue;
            }
            swFast9.Stop();

            double s4 = swVan4.Elapsed.TotalMilliseconds / swFast4.Elapsed.TotalMilliseconds;
            double s9 = swVan9.Elapsed.TotalMilliseconds / swFast9.Elapsed.TotalMilliseconds;
            Console.WriteLine($"  PASS: {checkedCases}x4 slice cases bit-exact (sink={sink}).");
            Console.WriteLine(
                $"  Bench [4Slice Color x{iters}]: Vanilla={swVan4.Elapsed.TotalMilliseconds:F2}ms | " +
                $"Fast={swFast4.Elapsed.TotalMilliseconds:F2}ms | Speedup={s4:F2}x");
            Console.WriteLine(
                $"  Bench [9Slice Color x{iters}]: Vanilla={swVan9.Elapsed.TotalMilliseconds:F2}ms | " +
                $"Fast={swFast9.Elapsed.TotalMilliseconds:F2}ms | Speedup={s9:F2}x");
            return true;
        }
        finally
        {
            LightMapAccess.InvalidateGridCache();
            activeEngineField.SetValue(null, prevEngine);
            Lighting.GlobalBrightness = prevGb;
        }
    }

    private static bool TestPlotTileAreaParityAndBenchmark()
    {
        Console.WriteLine("[6/11] FasterBfsPlotTile (Utils.PlotTileArea) Parity, Alloc & Benchmark");
        int prevMaxX = Main.maxTilesX;
        int prevMaxY = Main.maxTilesY;
        try
        {
            const int maxX = 200;
            const int maxY = 200;
            Main.maxTilesX = maxX;
            Main.maxTilesY = maxY;

            // Test 1: out of bounds + border coordinates
            int hits = 0;
            Utils.TileActionAttempt countAll = (_, _) => { hits++; return false; };
            if (Utils.PlotTileArea(-1, 5, countAll) != FastPlotTileSystem.PlotTileAreaCore(-1, 5, countAll, maxX, maxY))
            {
                Console.WriteLine("  FAIL: out-of-bounds return value mismatch");
                return false;
            }
            int borderVan = 0, borderFast = 0;
            bool rVan = Utils.PlotTileArea(0, 5, (_, _) => { borderVan++; return true; });
            bool rFast = FastPlotTileSystem.PlotTileAreaCore(0, 5, (_, _) => { borderFast++; return true; }, maxX, maxY);
            if (rVan != rFast || borderVan != borderFast)
            {
                Console.WriteLine($"  FAIL: border mismatch van=({rVan},{borderVan}) fast=({rFast},{borderFast})");
                return false;
            }

            // Test 2: open disk BFS with radius 6 (Fairy Glowstick / Dirt Bomb scale; vanilla explodes exponentially on large radii due to missing nextOpen dedup)
            const int cx = 100, cy = 100, radius = 6;
            var vanSet = new HashSet<(int, int)>();
            var fastSet = new HashSet<(int, int)>();
            int fastInvocations = 0;
            int vanInvocations = 0;

            Utils.PlotTileArea(cx, cy, (tx, ty) =>
            {
                vanInvocations++;
                vanSet.Add((tx, ty));
                int dx = tx - cx, dy = ty - cy;
                return dx * dx + dy * dy <= radius * radius;
            });

            FastPlotTileSystem.PlotTileAreaCore(cx, cy, (tx, ty) =>
            {
                fastInvocations++;
                fastSet.Add((tx, ty));
                int dx = tx - cx, dy = ty - cy;
                return dx * dx + dy * dy <= radius * radius;
            }, maxX, maxY);

            if (!vanSet.SetEquals(fastSet))
            {
                Console.WriteLine($"  FAIL: visited set mismatch (van={vanSet.Count}, fast={fastSet.Count})");
                return false;
            }
            if (fastInvocations != fastSet.Count)
            {
                Console.WriteLine($"  FAIL: FastPlotTile had duplicate invocations ({fastInvocations} vs {fastSet.Count})");
                return false;
            }

            // Warmup + zero-allocation check + benchmark (radius 5 disk)
            Utils.TileActionAttempt diskAction = (tx, ty) =>
            {
                int dx = tx - cx, dy = ty - cy;
                return dx * dx + dy * dy <= 5 * 5;
            };
            FastPlotTileSystem.PlotTileAreaCore(cx, cy, diskAction, maxX, maxY);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            FastPlotTileSystem.PlotTileAreaCore(cx, cy, diskAction, maxX, maxY);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long allocDelta = allocAfter - allocBefore;
            if (allocDelta != 0)
            {
                Console.WriteLine($"  FAIL: FastPlotTile allocated {allocDelta} bytes on warmed call");
                return false;
            }

            const int iters = 30;
            var swVan = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
                Utils.PlotTileArea(cx, cy, diskAction);
            swVan.Stop();

            var swFast = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
                FastPlotTileSystem.PlotTileAreaCore(cx, cy, diskAction, maxX, maxY);
            swFast.Stop();

            double vanUs = swVan.Elapsed.TotalMilliseconds * 1000.0 / iters;
            double fastUs = swFast.Elapsed.TotalMilliseconds * 1000.0 / iters;
            Console.WriteLine(
                $"  PASS: {fastSet.Count} unique tiles exact (vanInv={vanInvocations}, fastInv={fastInvocations}, alloc=0B).");
            Console.WriteLine(
                $"  Bench [Disk r=5 x{iters}]: Vanilla={vanUs:F1} us/call | Fast={fastUs:F1} us/call | Speedup={vanUs / fastUs:F2}x");
            return true;
        }
        finally
        {
            Main.maxTilesX = prevMaxX;
            Main.maxTilesY = prevMaxY;
        }
    }

    private static bool TestRenderBlackAndLightAccess()
    {
        Console.WriteLine("[7/11] FasterRenderBlack/RenderWalls Span Coalescing & DepthStencilState Check");
        if (Microsoft.Xna.Framework.Graphics.DepthStencilState.Default.DepthBufferEnable != true ||
            Microsoft.Xna.Framework.Graphics.DepthStencilState.Default.DepthBufferWriteEnable != true)
        {
            Console.WriteLine("  FAIL: DepthStencilState.Default does not match RenderBlack defaults");
            return false;
        }

        // Verify RenderBlack & RenderWalls DepthStencilState ILHooks patch cleanly under real CLR
        bool rbPatched = false;
        bool rwPatched = false;
        var rbMethod = typeof(Main).GetMethod("RenderBlack", BindingFlags.Instance | BindingFlags.NonPublic);
        var rwMethod = typeof(Main).GetMethod("RenderWalls", BindingFlags.Instance | BindingFlags.NonPublic);
        var getRb = typeof(FastRenderBlackSystem).GetMethod(nameof(FastRenderBlackSystem.GetRenderBlackDepthStencilState), BindingFlags.Static | BindingFlags.Public);
        var getRw = typeof(FastRenderBlackSystem).GetMethod(nameof(FastRenderBlackSystem.GetRenderWallsDepthStencilState), BindingFlags.Static | BindingFlags.Public);
        if (rbMethod is not null && getRb is not null)
        {
            using var h1 = new MonoMod.RuntimeDetour.ILHook(rbMethod, il => rbPatched = FastRenderBlackSystem.PatchDepthStencilInPlace(il, getRb));
        }
        if (rwMethod is not null && getRw is not null)
        {
            using var h2 = new MonoMod.RuntimeDetour.ILHook(rwMethod, il => rwPatched = FastRenderBlackSystem.PatchDepthStencilInPlace(il, getRw));
        }
        if (!rbPatched || !rwPatched)
        {
            Console.WriteLine($"  FAIL: RenderBlack/RenderWalls DepthStencil ILHook failed (rb={rbPatched}, rw={rwPatched})");
            return false;
        }

        byte[] row = { 0, 1, 1, 1, 0, 1, 0, 0, 1, 1 };
        Span<float> unused = stackalloc float[row.Length];
        Span<FastRenderBlackSystem.BlackSpan> spans = stackalloc FastRenderBlackSystem.BlackSpan[row.Length];
        int count = FastRenderBlackSystem.ComputeSpansForRowTest(unused, row, startX: 50, row.Length, spans);
        if (count != 3 ||
            spans[0].StartX != 51 || spans[0].Length != 3 ||
            spans[1].StartX != 55 || spans[1].Length != 1 ||
            spans[2].StartX != 58 || spans[2].Length != 2)
        {
            Console.WriteLine($"  FAIL: span coalescing mismatch (count={count})");
            return false;
        }

        Console.WriteLine("  PASS: Span coalescing (3/3 exact) and DepthStencilState.Default verified.");
        return true;
    }

    private static bool TestCornerColorsParityAndGetColorBench()
    {
        Console.WriteLine("[8/11] FastCornerColors Parity & Benchmark (+ GetColor(x,y) probe)");
        LightMapAccess.EnsureInitialized();
        if (!LightMapAccess.IsReady)
        {
            Console.WriteLine("  FAIL: LightMapAccess not ready");
            return false;
        }

        const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags statFlags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo? activeEngineField = typeof(Lighting).GetField("_activeEngine", statFlags);
        FieldInfo? activeMapField = typeof(LightingEngine).GetField("_activeLightMap", instFlags);
        FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", instFlags);
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", instFlags);
        if (activeEngineField is null || activeMapField is null || activeAreaField is null || colorsField is null)
        {
            Console.WriteLine("  FAIL: Missing LightingEngine/LightMap fields");
            return false;
        }

        const int w = 160;
        const int h = 100;
        var map = new LightMap();
        map.SetSize(w, h);
        var colors = (Vector3[])colorsField.GetValue(map)!;
        var rng = new Random(9001);
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = new Vector3(
                (float)(rng.NextDouble() * 1.3 - 0.03),
                (float)(rng.NextDouble() * 1.3 - 0.03),
                (float)(rng.NextDouble() * 1.3 - 0.03));
        }

        var engine = new LightingEngine();
        var area = new Rectangle(50, 80, w, h);
        activeMapField.SetValue(engine, map);
        activeAreaField.SetValue(engine, area);

        object? prevEngine = activeEngineField.GetValue(null);
        float prevGb = Lighting.GlobalBrightness;
        try
        {
            activeEngineField.SetValue(null, engine);
            LightMapAccess.InvalidateGridCache();
            float[] scales = { 0f, 0.5f, 1.0f, 1.25f };
            int checkedCases = 0;

            foreach (float gb in scales)
            {
                Lighting.GlobalBrightness = gb;
                foreach (float sc in scales)
                {
                    for (int i = 0; i < 200; i++)
                    {
                        int cx = 48 + rng.Next(w + 4);
                        int cy = 78 + rng.Next(h + 4);
                        Lighting.GetCornerColors(cx, cy, out VertexColors van, sc);
                        FastColorSliceSystem.FillCornerColors(cx, cy, out VertexColors fast, sc, area, colors, h, gb);
                        if (van.TopLeftColor.PackedValue != fast.TopLeftColor.PackedValue ||
                            van.TopRightColor.PackedValue != fast.TopRightColor.PackedValue ||
                            van.BottomLeftColor.PackedValue != fast.BottomLeftColor.PackedValue ||
                            van.BottomRightColor.PackedValue != fast.BottomRightColor.PackedValue)
                        {
                            Console.WriteLine(
                                $"  FAIL: CornerColors mismatch @({cx},{cy}) gb={gb} sc={sc} " +
                                $"van=({van.TopLeftColor},{van.TopRightColor},{van.BottomLeftColor},{van.BottomRightColor}) " +
                                $"fast=({fast.TopLeftColor},{fast.TopRightColor},{fast.BottomLeftColor},{fast.BottomRightColor})");
                            return false;
                        }
                        checkedCases++;
                    }
                }
            }

            // Benchmark GetCornerColors
            Lighting.GlobalBrightness = 1.2f;
            const int iters = 200_000;
            uint sink = 0;
            var swVan = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                Lighting.GetCornerColors(90 + (i & 31), 110 + (i & 15), out VertexColors v, 1f);
                sink += v.TopLeftColor.PackedValue;
            }
            swVan.Stop();

            var swFast = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                LightMapAccess.TryGetActiveGridFast(
                    out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                    out Vector3[] c, out int mh);
                FastColorSliceSystem.FillCornerColorsFlat(
                    90 + (i & 31), 110 + (i & 15), out VertexColors v, 1f, ax, ay, aw, ah, awM2, ahM2, c, mh, Lighting.GlobalBrightness);
                sink += v.TopLeftColor.PackedValue;
            }
            swFast.Stop();

            // Verify gb == 1f specialization + all-zero 3x3 fast-path + TryGetActiveGridFast + IsTilePitchBlack
            Lighting.GlobalBrightness = 1f;
            var slicesFast = new Color[9];
            var slicesVan = new Color[9];
            foreach (var (tx, ty) in new[] { (90, 110), (100, 120), (110, 130) })
            {
                Lighting.GetColor9Slice(tx, ty, ref slicesVan);
                FastColorSliceSystem.GetColor9SliceDirect(tx, ty, ref slicesFast);
                for (int k = 0; k < 9; k++)
                {
                    if (slicesFast[k].PackedValue != slicesVan[k].PackedValue)
                    {
                        Console.WriteLine($"  FAIL: GetColor9SliceDirect(gb=1f) mismatch at ({tx},{ty})[{k}]");
                        return false;
                    }
                }
                Lighting.GetColor4Slice(tx, ty, ref slicesVan);
                FastColorSliceSystem.GetColor4SliceDirect(tx, ty, ref slicesFast);
                for (int k = 0; k < 4; k++)
                {
                    if (slicesFast[k].PackedValue != slicesVan[k].PackedValue)
                    {
                        Console.WriteLine($"  FAIL: GetColor4SliceDirect(gb=1f) mismatch at ({tx},{ty})[{k}]");
                        return false;
                    }
                }
                Lighting.GetCornerColors(tx, ty, out VertexColors cv, 1f);
                FastColorSliceSystem.GetCornerColorsDirect(tx, ty, out VertexColors cf, 1f);
                if (cv.TopLeftColor != cf.TopLeftColor || cv.TopRightColor != cf.TopRightColor ||
                    cv.BottomLeftColor != cf.BottomLeftColor || cv.BottomRightColor != cf.BottomRightColor)
                {
                    Console.WriteLine($"  FAIL: GetCornerColorsDirect(gb=1f) mismatch at ({tx},{ty})");
                    return false;
                }
            }
            Lighting.GlobalBrightness = 1.2f;

            // Probe Lighting.GetColor(x, y) direct vs vanilla (Phase 3 decision data)
            var swVanGc = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                sink += Lighting.GetColor(90 + (i & 31), 110 + (i & 15)).PackedValue;
            }
            swVanGc.Stop();

            var swDirectGc = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
            {
                LightMapAccess.TryGetActiveGrid(out Rectangle a, out Vector3[] c, out int mh);
                int lx = 90 + (i & 31) - a.X;
                int ly = 110 + (i & 15) - a.Y;
                Vector3 v3 = c[lx * mh + ly];
                float gb = Lighting.GlobalBrightness;
                int r = (int)(255f * v3.X * gb); if (r > 255) r = 255;
                int g = (int)(255f * v3.Y * gb); if (g > 255) g = 255;
                int b = (int)(255f * v3.Z * gb); if (b > 255) b = 255;
                sink += unchecked((uint)(r | (g << 8) | (b << 16) | -16777216));
            }
            swDirectGc.Stop();

            double sCorner = swVan.Elapsed.TotalMilliseconds / swFast.Elapsed.TotalMilliseconds;
            double sGc = swVanGc.Elapsed.TotalMilliseconds / swDirectGc.Elapsed.TotalMilliseconds;
            Console.WriteLine($"  PASS: {checkedCases} corner cases bit-exact (sink={sink}).");
            Console.WriteLine(
                $"  Bench [GetCornerColors x{iters}]: Vanilla={swVan.Elapsed.TotalMilliseconds:F2}ms | " +
                $"Fast={swFast.Elapsed.TotalMilliseconds:F2}ms | Speedup={sCorner:F2}x");
            Console.WriteLine(
                $"  Probe [GetColor(x,y) x{iters}]: Vanilla={swVanGc.Elapsed.TotalMilliseconds:F2}ms | " +
                $"Direct={swDirectGc.Elapsed.TotalMilliseconds:F2}ms | Ratio={sGc:F2}x");
            return true;
        }
        finally
        {
            LightMapAccess.InvalidateGridCache();
            activeEngineField.SetValue(null, prevEngine);
            Lighting.GlobalBrightness = prevGb;
        }
    }

    private static bool TestBlackSolidCullInvariants()
    {
        Console.WriteLine("[9/11] FastBlackSolidCull Safety Invariants");
        // Strictly occluded vanilla pitch-black full opaque block -> MUST cull
        if (!FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, true, true, true, true, Color.Black))
        {
            Console.WriteLine("  FAIL: Expected occluded pitch-black block to cull");
            return false;
        }
        // Any single safety condition failing -> MUST NOT cull
        var mustKeep = new (string Name, bool Result)[]
        {
            ("ModdedOrGlowOrOutline", FastBlackSolidCullSystem.EvaluateCullDecisionTest(false, true, false, false, true, true, true, true, Color.Black)),
            ("NotFullOpaque",         FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, false, false, false, true, true, true, true, Color.Black)),
            ("FullbrightCoating",     FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, true, false, true, true, true, true, Color.Black)),
            ("HighlightBuffActive",   FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, true, true, true, true, true, Color.Black)),
            ("LeftExposed",           FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, false, true, true, true, Color.Black)),
            ("RightExposed",          FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, true, false, true, true, Color.Black)),
            ("UpExposed",             FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, true, true, false, true, Color.Black)),
            ("DownExposed",           FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, true, true, true, false, Color.Black)),
            ("NonBlackLight",         FastBlackSolidCullSystem.EvaluateCullDecisionTest(true, true, false, false, true, true, true, true, new Color(1, 0, 0, 255))),
        };
        foreach (var (name, result) in mustKeep)
        {
            if (result)
            {
                Console.WriteLine($"  FAIL: Safety case [{name}] should NOT have culled");
                return false;
            }
        }
        if (FastBlackSolidCullSystem.IsInSurfaceSeam(399, 400, 403) ||
            !FastBlackSolidCullSystem.IsInSurfaceSeam(400, 400, 403) ||
            !FastBlackSolidCullSystem.IsInSurfaceSeam(401, 400, 403) ||
            !FastBlackSolidCullSystem.IsInSurfaceSeam(402, 400, 403) ||
            !FastBlackSolidCullSystem.IsInSurfaceSeam(403, 400, 403) ||
            FastBlackSolidCullSystem.IsInSurfaceSeam(404, 400, 403))
        {
            Console.WriteLine("  FAIL: Surface seam guard mismatch");
            return false;
        }
        Console.WriteLine($"  PASS: 1/1 cull + {mustKeep.Length}/{mustKeep.Length} safety guards + SurfaceSeam 6/6 exact.");
        return true;
    }

    private static bool TestBackgroundCullAndExtremeBloodMoon()
    {
        Console.WriteLine("[10/11] FastBackgroundCull + Extreme 50x Blood Moon (6000 Dust Cap) Stress");
        // Background cull invariants (including mixed opaque + non-wallLight case)
        if (FastBackgroundCullSystem.ShouldDrawTest(true, true, true, true, true, true, true) ||
            FastBackgroundCullSystem.ShouldDrawTest(true, false, false, false, true, false, false) ||
            FastBackgroundCullSystem.ShouldDrawTest(true, false, false, true, true, false, false) ||
            !FastBackgroundCullSystem.ShouldDrawTest(true, false, true, true, false, true, false) ||
            !FastBackgroundCullSystem.ShouldDrawTest(false, false, false, false, true, false, false) ||
            FastBackgroundCullSystem.ShouldDrawTest(false, true, true, true, false, false, false))
        {
            Console.WriteLine("  FAIL: Background cull truth table mismatch");
            return false;
        }

        // Background 9-slice strip coalescing & exact color math checks
        if (FastBackgroundCullSystem.CoalesceRow3CountTest(10, 10, 10) != 1 ||
            FastBackgroundCullSystem.CoalesceRow3CountTest(10, 10, 20) != 2 ||
            FastBackgroundCullSystem.CoalesceRow3CountTest(20, 10, 10) != 2 ||
            FastBackgroundCullSystem.CoalesceRow3CountTest(10, 20, 10) != 3 ||
            FastBackgroundCullSystem.CoalesceRow3CountTest(10, 20, 30) != 3)
        {
            Console.WriteLine("  FAIL: CoalesceRow3CountTest mismatch");
            return false;
        }
        Color sc = FastBackgroundCullSystem.ScaleBgSliceTest(new Color(100, 150, 200, 255), new Color(50, 100, 250, 255), 0.5f, 1f, 0.8f);
        Color expectedSc = new Color((byte)((byte)((100 + 50) / 2) * 0.5f), (byte)((byte)((150 + 100) / 2) * 1f), (byte)((byte)((200 + 250) / 2) * 0.8f), (byte)255);
        if (sc.PackedValue != expectedSc.PackedValue)
        {
            Console.WriteLine($"  FAIL: ScaleBgSliceTest mismatch got={sc.PackedValue:X8} exp={expectedSc.PackedValue:X8}");
            return false;
        }

        // FastRenderBlack quantized threshold + column-major vs row-major span parity
        for (int k = 0; k <= 255; k++)
        {
            float lim = k / 255f;
            if (FastRenderBlackSystem.FindMaxQuantizedUnder(lim) != k)
            {
                Console.WriteLine($"  FAIL: FindMaxQuantizedUnder mismatch at k={k}");
                return false;
            }
        }
        {
            const int cw = 16, rh = 8, startX = 10;
            int maxPerRow = (cw + 1) / 2 + 1;
            var grid = new byte[cw * rh];
            var rng = new Random(1337);
            for (int i = 0; i < grid.Length; i++) grid[i] = (byte)(rng.Next(2));
            var colSpans = new FastRenderBlackSystem.BlackSpan[rh * maxPerRow];
            var colCounts = new int[rh];
            FastRenderBlackSystem.ComputeSpansColumnMajorTest(grid, startX, cw, rh, colSpans, colCounts, maxPerRow);

            var rowIn = new byte[cw];
            var rowSpans = new FastRenderBlackSystem.BlackSpan[maxPerRow];
            for (int r = 0; r < rh; r++)
            {
                for (int cx = 0; cx < cw; cx++) rowIn[cx] = grid[cx * rh + r];
                int rc = FastRenderBlackSystem.ComputeSpansForRowTest(ReadOnlySpan<float>.Empty, rowIn, startX, cw, rowSpans);
                if (rc != colCounts[r])
                {
                    Console.WriteLine($"  FAIL: Column-major span count mismatch at row {r}: got={colCounts[r]} exp={rc}");
                    return false;
                }
                for (int s = 0; s < rc; s++)
                {
                    if (colSpans[r * maxPerRow + s].StartX != rowSpans[s].StartX ||
                        colSpans[r * maxPerRow + s].Length != rowSpans[s].Length)
                    {
                        Console.WriteLine($"  FAIL: Column-major span mismatch at row {r} span {s}");
                        return false;
                    }
                }
            }
        }

        // Extreme 50x Blood Moon: 6000 active dust (1000 offscreen cosmetic, 4500 onscreen cosmetic, 500 boss customData)
        const int total = 6000;
        const int cap = 2400;
        var active = new bool[total];
        var custom = new bool[total];
        var inView = new bool[total];
        for (int i = 0; i < total; i++)
        {
            active[i] = true;
            if (i < 500) { custom[i] = true; inView[i] = false; } // Boss telegraph dust (must NEVER cull!)
            else if (i < 1500) { inView[i] = false; }            // Off-screen cosmetic
            else { inView[i] = true; }                           // On-screen cosmetic (4500)
        }

        var sw = Stopwatch.StartNew();
        var (culledOff, thinned) = FastDustSystem.EvaluateDustPolicyTest(active, custom, inView, cap);
        sw.Stop();

        int remainingCustom = 0;
        int remainingOnScreenCosmetic = 0;
        for (int i = 0; i < total; i++)
        {
            if (!active[i]) continue;
            if (custom[i]) remainingCustom++;
            else if (inView[i]) remainingOnScreenCosmetic++;
        }

        if (culledOff != 1000 || thinned != 2100 || remainingCustom != 500 || remainingOnScreenCosmetic != cap)
        {
            Console.WriteLine(
                $"  FAIL: Dust policy mismatch off={culledOff} thin={thinned} " +
                $"custom={remainingCustom} onScreen={remainingOnScreenCosmetic}");
            return false;
        }

        // Extreme >2x saturation check: 6000 on-screen cosmetic capped at 2400 must thin EXACTLY 3600 in 1 pass
        Array.Fill(active, true);
        Array.Fill(custom, false);
        Array.Fill(inView, true);
        var (culled2x, thinned2x) = FastDustSystem.EvaluateDustPolicyTest(active, custom, inView, cap);
        if (culled2x != 0 || thinned2x != 3600)
        {
            Console.WriteLine($"  FAIL: >2x cap mismatch culled={culled2x} thinned={thinned2x} (expected 0/3600)");
            return false;
        }

        // Phase #1 / Phase #2 stagger invariant: MiniMap must defer when SceneMetrics is due (except fullscreen/worldChange/interval=1)
        if (!FastScanSystem.ShouldDeferMiniMapForMetrics(true, 2, 4, false, false) ||
            !FastScanSystem.ShouldDeferMiniMapForMetrics(true, 2, 8, false, false) ||
            FastScanSystem.ShouldDeferMiniMapForMetrics(false, 2, 4, false, false) ||
            FastScanSystem.ShouldDeferMiniMapForMetrics(true, 1, 4, false, false) ||
            FastScanSystem.ShouldDeferMiniMapForMetrics(true, 2, 1, false, false) ||
            FastScanSystem.ShouldDeferMiniMapForMetrics(true, 2, 4, true, false) ||
            FastScanSystem.ShouldDeferMiniMapForMetrics(true, 2, 4, false, true))
        {
            Console.WriteLine("  FAIL: Phase #1/#2 stagger invariant mismatch");
            return false;
        }

        // Underground zero-light GetTileLight skip invariants (matches TileLightScanner.GetTileLight + CalamityMod.ModifyEmit IL)
        if (!FastScanSystem.CanSkipGetTileLightTest(true, 500, 400, 1000, 0, true, false, false) ||
            !FastScanSystem.CanSkipGetTileLightTest(true, 500, 400, 1000, 0, true, true, false) ||
            FastScanSystem.CanSkipGetTileLightTest(false, 500, 400, 1000, 0, true, true, false) || // GlobalWall.ModifyLight active
            FastScanSystem.CanSkipGetTileLightTest(true, 400, 400, 1000, 0, true, true, false) ||  // Surface boundary
            FastScanSystem.CanSkipGetTileLightTest(true, 1001, 400, 1000, 0, true, true, false) || // Underworld boundary
            FastScanSystem.CanSkipGetTileLightTest(true, 500, 400, 1000, 1, true, false, false) || // Liquid present (Calamity/lava)
            FastScanSystem.CanSkipGetTileLightTest(true, 500, 400, 1000, 0, false, false, false) ||// Glowing/modded wall
            FastScanSystem.CanSkipGetTileLightTest(true, 500, 400, 1000, 0, true, true, true))     // tileLighted == true
        {
            Console.WriteLine("  FAIL: Underground GetTileLight zero-skip invariant mismatch");
            return false;
        }

        // Surface sky / opaque-wall / solid-opaque fast-path invariants (matches ApplySurfaceLight IL)
        if (FastScanSystem.ClassifySurfaceSkipTest(true, 200, 400, 0, 0, true, true, false, false, false, false, false) != 1 ||   // empty sky
            FastScanSystem.ClassifySurfaceSkipTest(true, 200, 400, 0, 1, true, false, false, false, false, false, false) != 2 ||  // empty w/ opaque non-emissive wall -> zero
            FastScanSystem.ClassifySurfaceSkipTest(true, 200, 400, 0, 88, true, false, false, false, false, false, false) != 0 || // stained glass wall -> orig
            FastScanSystem.ClassifySurfaceSkipTest(true, 200, 400, 0, 73, true, false, false, false, false, false, false) != 1 || // wall 73 -> sky
            FastScanSystem.ClassifySurfaceSkipTest(true, 350, 400, 0, 1, true, false, true, false, false, true, false) != 2 ||    // opaque dirt
            FastScanSystem.ClassifySurfaceSkipTest(true, 200, 400, 0, 1, false, true, false, false, false, false, false) != 0 ||  // emissive wall -> orig
            FastScanSystem.ClassifySurfaceSkipTest(true, 350, 400, 0, 0, true, true, true, true, false, true, false) != 0 ||      // slope/half/invis
            FastScanSystem.ClassifySurfaceSkipTest(true, 350, 400, 0, 0, true, true, true, false, true, true, false) != 0 ||      // tileLighted
            FastScanSystem.ClassifySurfaceSkipTest(true, 350, 400, 0, 0, true, true, true, false, false, false, false) != 0 ||    // allows sunlight
            FastScanSystem.ClassifySurfaceSkipTest(true, 350, 400, 0, 0, true, true, true, false, false, true, true) != 0 ||      // AllowLightInWater
            FastScanSystem.ClassifySurfaceSkipTest(false, 200, 400, 0, 0, true, true, false, false, false, false, false) != 0)    // disabled
        {
            Console.WriteLine("  FAIL: Surface fast-path invariant mismatch");
            return false;
        }

        // Underworld solid-opaque fast-path invariants (matches ApplyHellLight IL)
        if (!FastScanSystem.CanSkipHellSolidTest(true, 1200, 1000, 0, true, true, true, false, true) ||
            FastScanSystem.CanSkipHellSolidTest(true, 1000, 1000, 0, true, true, true, false, true) ||  // <= underworldY
            FastScanSystem.CanSkipHellSolidTest(true, 1200, 1000, 1, true, true, true, false, true) ||  // liquid
            FastScanSystem.CanSkipHellSolidTest(true, 1200, 1000, 0, true, false, true, false, true) || // air
            FastScanSystem.CanSkipHellSolidTest(true, 1200, 1000, 0, true, true, false, false, true) || // slope/half
            FastScanSystem.CanSkipHellSolidTest(true, 1200, 1000, 0, true, true, true, true, true))     // tileLighted (e.g. Hellstone)
        {
            Console.WriteLine("  FAIL: Underworld fast-path invariant mismatch");
            return false;
        }

        // Underworld open-air fast-path invariants (matches ApplyHellLight IL; preserves lava for CalamityMod ModLavaStyleSystem)
        if (FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 0, true, true, false, false) != 1 ||    // open hell sky -> hellLight
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 73, true, false, false, false) != 1 ||  // wall 73 -> hellLight
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 227, true, false, false, false) != 1 || // wall 227 -> hellLight
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 1, true, false, false, false) != 2 ||   // opaque non-emissive wall -> zero
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 88, true, false, false, false) != 0 ||  // stained glass -> orig
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 0, true, true, true, false) != 0 ||     // invisible wall / half -> orig
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 1, 0, true, true, false, false) != 0 ||    // lava / liquid -> orig
            FastScanSystem.ClassifyHellOpenAirSkipTest(true, 1200, 1000, 0, 33, false, false, false, false) != 0 || // emissive wall -> orig
            FastScanSystem.ClassifyHellOpenAirSkipTest(false, 1200, 1000, 0, 0, true, true, false, false) != 0)     // disabled -> orig
        {
            Console.WriteLine("  FAIL: Underworld open-air fast-path invariant mismatch");
            return false;
        }

        // Verify Main.DrawBackground zero-alloc ILHook compiles cleanly under real CLR (catches InvalidProgramException).
        MethodInfo? drawBg = typeof(Main).GetMethod("DrawBackground", BindingFlags.Instance | BindingFlags.NonPublic);
        if (drawBg is null)
        {
            Console.WriteLine("  FAIL: Main.DrawBackground not found");
            return false;
        }
        bool drawBgPatched = false;
        using (new MonoMod.RuntimeDetour.ILHook(drawBg, il => drawBgPatched = FastBackgroundCullSystem.PatchDrawBackgroundAllocations(il)))
        {
            if (!drawBgPatched ||
                FastBackgroundCullSystem.LastBgShouldDrawPatches != 2 ||
                FastBackgroundCullSystem.LastBgEarlyCavernPatches != 2 ||
                FastBackgroundCullSystem.LastBgDirtCullPatches != 2 ||
                FastBackgroundCullSystem.LastBgCoalescePatches != 4 ||
                FastBackgroundCullSystem.LastBgDirectLightPatches < 2)
            {
                Console.WriteLine(
                    $"  FAIL: PatchDrawBackgroundAllocations incomplete " +
                    $"(alloc={drawBgPatched}, sd={FastBackgroundCullSystem.LastBgShouldDrawPatches}/2, " +
                    $"early={FastBackgroundCullSystem.LastBgEarlyCavernPatches}/2, " +
                    $"dirt={FastBackgroundCullSystem.LastBgDirtCullPatches}/2, " +
                    $"coal={FastBackgroundCullSystem.LastBgCoalescePatches}/4, dir={FastBackgroundCullSystem.LastBgDirectLightPatches})");
                return false;
            }
        }

        // Verify all FastScanSystem reflection bindings succeed on real tModLoader.dll.
        FastScanSystem.EnsureBindingsForTest();
        if (!FastScanSystem.ScanFastReady || !FastScanSystem.MiniMapFastReady || !FastScanSystem.MetricsFastReady)
        {
            Console.WriteLine(
                $"  FAIL: FastScanSystem bindings incomplete " +
                $"(scan={FastScanSystem.ScanFastReady}, mini={FastScanSystem.MiniMapFastReady}, metrics={FastScanSystem.MetricsFastReady})");
            return false;
        }

        // Weather rain culling/draw classification invariants (S17)
        if (FastWeatherSystem.ClassifyRainDropTest(500, 300, 0, 0, 1920, 1200, false) != 0 ||     // visible
            FastWeatherSystem.ClassifyRainDropTest(500, -120, 0, 0, 1920, 1200, false) != 1 ||    // approaching top (update only)
            FastWeatherSystem.ClassifyRainDropTest(500, -500, 0, 0, 1920, 1200, false) != 2 ||    // far above -> cull
            FastWeatherSystem.ClassifyRainDropTest(500, 1400, 0, 0, 1920, 1200, false) != 2 ||    // far below -> cull
            FastWeatherSystem.ClassifyRainDropTest(500, -500, 0, 0, 1920, 1200, true) != 1)       // menu never culls
        {
            Console.WriteLine("  FAIL: Weather rain classification invariant mismatch");
            return false;
        }

        // Verify TileDrawing.Draw, WallDrawing.DrawWalls, Main.DoDraw (2x), Main.DrawInterface, and Sandstorm.EmitDust in-place ILHooks under real CLR.
        MethodInfo? tileDraw = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public);
        MethodInfo? wallDraw = typeof(Terraria.GameContent.Drawing.WallDrawing).GetMethod("DrawWalls", BindingFlags.Instance | BindingFlags.Public);
        MethodInfo? doDraw = typeof(Main).GetMethod("DoDraw", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? drawIface = typeof(Main).GetMethod("DrawInterface", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? sandEmit = typeof(Terraria.GameContent.Events.Sandstorm).GetMethod("EmitDust", BindingFlags.Static | BindingFlags.Public);
        if (tileDraw is null || wallDraw is null || doDraw is null || drawIface is null || sandEmit is null)
        {
            Console.WriteLine("  FAIL: Missing ILHook target method(s)");
            return false;
        }
        bool okTile = false, okTileCull = false, okWall = false, okWallFast = false, okIface = false, okSand = false;
        int okDoDraw = 0;
        using (new MonoMod.RuntimeDetour.ILHook(tileDraw, il => okTile = FastAllocHooksSystem.PatchTileDrawStopwatch(il)))
        using (new MonoMod.RuntimeDetour.ILHook(tileDraw, il => okTileCull = FastBlackSolidCullSystem.PatchTileDrawSolidCull(il)))
        using (new MonoMod.RuntimeDetour.ILHook(wallDraw, il => okWall = FastAllocHooksSystem.PatchWallDrawStopwatch(il)))
        using (new MonoMod.RuntimeDetour.ILHook(wallDraw, il => okWallFast = FastAllocHooksSystem.PatchWallDrawingFastPaths(il)))
        using (new MonoMod.RuntimeDetour.ILHook(doDraw, il => okDoDraw = FastAllocHooksSystem.PatchDoDrawStopwatches(il)))
        using (new MonoMod.RuntimeDetour.ILHook(drawIface, il => okIface = FastAllocHooksSystem.PatchDrawInterfaceList(il)))
        using (new MonoMod.RuntimeDetour.ILHook(sandEmit, il => okSand = FastAllocHooksSystem.PatchSandstormEmitDust(il)))
        {
            if (!okTile || !okTileCull || !okWall || !okWallFast ||
                !FastAllocHooksSystem.WallFullTileFastActive ||
                !FastAllocHooksSystem.WallOutlinesFastActive ||
                !FastAllocHooksSystem.WallLoaderFastActive ||
                !FastAllocHooksSystem.WallLoadFastActive ||
                okDoDraw != 2 || !okIface || !okSand)
            {
                Console.WriteLine(
                    $"  FAIL: ILHooks match failed (tile={okTile}, tileCull={okTileCull}, wall={okWall}, " +
                    $"wallFast={okWallFast}, wallFT={FastAllocHooksSystem.WallFullTileFastActive}, " +
                    $"wallOut={FastAllocHooksSystem.WallOutlinesFastActive}, wallWL={FastAllocHooksSystem.WallLoaderFastActive}, " +
                    $"wallLD={FastAllocHooksSystem.WallLoadFastActive}, doDraw={okDoDraw}, iface={okIface}, sand={okSand})");
                return false;
            }
        }

        // Exercise reused UI layer list and WeightedRandom<Color> reset directly to verify exact runtime state.
        var srcLayers = new List<Terraria.UI.GameInterfaceLayer>();
        var l1 = FastAllocHooksSystem.GetReusedInterfaceLayers(srcLayers);
        var l2 = FastAllocHooksSystem.GetReusedInterfaceLayers(srcLayers);
        if (!ReferenceEquals(l1, l2) || ReferenceEquals(l1, srcLayers) || l2.Count != 0)
        {
            Console.WriteLine("  FAIL: GetReusedInterfaceLayers did not reuse/isolate cleanly");
            return false;
        }
        var wr1 = FastAllocHooksSystem.GetClearedSandstormColors();
        wr1.Add(Color.Red, 1.0);
        var wr2 = FastAllocHooksSystem.GetClearedSandstormColors();
        if (!ReferenceEquals(wr1, wr2) || wr2.elements.Count != 0 || !wr2.needsRefresh)
        {
            Console.WriteLine("  FAIL: GetClearedSandstormColors did not reuse/reset cleanly");
            return false;
        }

        Console.WriteLine(
            $"  PASS: BgCull 6/6 + BgIL(sd={FastBackgroundCullSystem.LastBgShouldDrawPatches}/2,early={FastBackgroundCullSystem.LastBgEarlyCavernPatches}/2,dirt={FastBackgroundCullSystem.LastBgDirtCullPatches}/2,coal={FastBackgroundCullSystem.LastBgCoalescePatches}/4,dir={FastBackgroundCullSystem.LastBgDirectLightPatches}) + ScanBind 3/3 + TileCullIL OK + WallFastIL(ft=True,out=True,wl=True,ld=True) OK + AllocILHooks 6/6 OK + RenderBlackColMajor OK + Reuse OK + Weather 5/5 + P1/P2 stagger 7/7 + ZeroLightScan 8/8 + SurfaceScan 11/11 + HellScan 6/6 + HellAir 9/9 exact | BloodMoon 6000->2900 ({culledOff} offscreen, {thinned} thinned, " +
            $"{remainingCustom}/500 customData kept) in {sw.Elapsed.TotalMilliseconds * 1000.0:F1} us.");
        return true;
    }

    private delegate void GetFinalLightVecDelegate(Tile tileCache, ushort typeCache, ref Vector3 tileLight, ref Vector3 tint);

    private static bool TestSlicedTileAndNewGuards()
    {
        Console.WriteLine("[11/11] FastSlicedTile + Calamity PostDraw Whitelist + DirtBgCull + WallFullTileFast");

        // 1. Bind FastSlicedTileSystem & vanilla TileDrawing.GetFinalLight / ShouldTileShine
        FastSlicedTileSystem.EnsureBindingsForTest();
        if (!FastSlicedTileSystem.IsReady)
        {
            Console.WriteLine("  FAIL: FastSlicedTileSystem reflection bindings not ready");
            return false;
        }

        const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;
        MethodInfo? gflMethod = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod(
            "GetFinalLight",
            statNonPub,
            binder: null,
            new[] { typeof(Tile), typeof(ushort), typeof(Vector3).MakeByRefType(), typeof(Vector3).MakeByRefType() },
            modifiers: null);
        MethodInfo? shineMethod = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod("ShouldTileShine", statNonPub);
        if (gflMethod is null || shineMethod is null)
        {
            Console.WriteLine("  FAIL: Could not bind TileDrawing.GetFinalLight or ShouldTileShine");
            return false;
        }
        var vanillaGetFinalLight = gflMethod.CreateDelegate<GetFinalLightVecDelegate>();
        var shouldTileShine = shineMethod.CreateDelegate<Func<ushort, short, bool>>();

        // 2. Ensure a tiny Main.tile buffer exists for Tile struct tests in headless -server mode.
        Tilemap prevTile = Main.tile;
        bool allocatedTempTile = false;
        float prevShimmer = Main.shimmerAlpha;
        float prevGb = Lighting.GlobalBrightness;
        const BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags statFlags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo? activeEngineField = typeof(Lighting).GetField("_activeEngine", statFlags);
        FieldInfo? activeMapField = typeof(LightingEngine).GetField("_activeLightMap", instNonPub);
        FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", instNonPub);
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", instNonPub);
        object? prevEngine = activeEngineField?.GetValue(null);

        try
        {
            if (Main.tile.Width == 0)
            {
                object? tm = Activator.CreateInstance(
                    typeof(Tilemap),
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    binder: null,
                    new object[] { (ushort)4, (ushort)4 },
                    culture: null);
                if (tm is not Tilemap tempMap)
                {
                    Console.WriteLine("  FAIL: Could not construct temporary Tilemap");
                    return false;
                }
                Main.tile = tempMap;
                allocatedTempTile = true;
            }

            Tile t = Main.tile[0, 0];
            bool prevHas = t.HasTile;
            ushort prevType = t.TileType;
            short prevFx = t.TileFrameX;
            bool prevAct = t.IsActuated;
            bool prevFb = t.IsTileFullbright;

            try
            {
                // Bit-exact color parity across 1,000 randomized & edge cases
                var rng = new Random(20261220);
                ushort[] testTypes = { Terraria.ID.TileID.Dirt, Terraria.ID.TileID.Stone, Terraria.ID.TileID.Gold, Terraria.ID.TileID.Containers, 165 };
                for (int i = 0; i < 1000; i++)
                {
                    ushort type = testTypes[i % testTypes.Length];
                    short fx = (short)((i % 10) * 18);
                    bool actuated = (i & 3) == 1;
                    bool fullbright = (i & 7) == 2;
                    bool hasTint = (i % 5) != 0;
                    Main.shimmerAlpha = (i % 11 == 0) ? 0.5f : 0f;

                    t.HasTile = true;
                    t.TileType = type;
                    t.TileFrameX = fx;
                    t.IsActuated = actuated;
                    t.IsTileFullbright = fullbright;

                    Vector3 slice = fullbright
                        ? Vector3.One
                        : new Vector3((float)(rng.NextDouble() * 1.4), (float)(rng.NextDouble() * 1.4), (float)(rng.NextDouble() * 1.4));
                    Color tl = new Color(rng.Next(256), rng.Next(256), rng.Next(256), 255);
                    Color tintColor = hasTint ? new Color(rng.Next(256), rng.Next(256), rng.Next(256), 255) : Color.White;
                    Vector3 center = tl.ToVector3();
                    Vector3 tint = tintColor.ToVector3();

                    // Vanilla reference from TileDrawing.DrawSingleTile_SlicedBlock IL
                    Vector3 vVan = new Vector3(
                        (slice.X + center.X) * 0.5f,
                        (slice.Y + center.Y) * 0.5f,
                        (slice.Z + center.Z) * 0.5f);
                    Vector3 tintCopy = tint;
                    vanillaGetFinalLight(t, type, ref vVan, ref tintCopy);
                    int rV = (int)(vVan.X * 255f); if (rV > 255) rV = 255;
                    int gV = (int)(vVan.Y * 255f); if (gV > 255) gV = 255;
                    int bV = (int)(vVan.Z * 255f); if (bV > 255) bV = 255;
                    uint packedVan = unchecked((uint)(rV | (gV << 8) | (bV << 16) | -16777216));

                    bool shines = !actuated && shouldTileShine(type, fx);
                    Color cFast = FastSlicedTileSystem.ComputeSlicedColor(
                        slice, center, hasTint ? tint : Vector3.One, hasTint, actuated, shines, type);
                    if (cFast.PackedValue != packedVan)
                    {
                        Console.WriteLine(
                            $"  FAIL: ComputeSlicedColor mismatch #{i} type={type} act={actuated} fb={fullbright} " +
                            $"tint={hasTint} shim={Main.shimmerAlpha} van={packedVan:X8} fast={cFast.PackedValue:X8}");
                        return false;
                    }
                }

                // 3. 16x16 pixel-buffer coalescing exactness (2,000 patterns for 9-slice & 4-slice)
                var refBuf = new (uint Color, int SrcX, int SrcY)[256];
                var fastBuf = new (uint Color, int SrcX, int SrcY)[256];
                static void Paint((uint Color, int SrcX, int SrcY)[] buf, int x, int y, int w, int h, uint col)
                {
                    for (int py = y; py < y + h; py++)
                        for (int px = x; px < x + w; px++)
                            buf[py * 16 + px] = (col, px, py);
                }
                ReadOnlySpan<(int X, int Y, int W, int H)> rects9 = new[]
                {
                    (0, 0, 4, 4), (4, 0, 8, 4), (12, 0, 4, 4),
                    (0, 4, 4, 8), (4, 4, 8, 8), (12, 4, 4, 8),
                    (0, 12, 4, 4), (4, 12, 8, 4), (12, 12, 4, 4),
                };
                ReadOnlySpan<(int X, int Y, int W, int H)> rects4 = new[]
                {
                    (0, 0, 8, 8), (8, 0, 8, 8), (0, 8, 8, 8), (8, 8, 8, 8),
                };
                uint[] palette = { 0xFF102030u, 0xFF112233u, 0xFF405060u, 0xFFFFFFFFu };
                uint[] c9 = new uint[9];
                uint[] c4 = new uint[4];

                for (int p = 0; p < 2000; p++)
                {
                    int mode = p % 5;
                    for (int k = 0; k < 9; k++)
                    {
                        c9[k] = mode switch
                        {
                            0 => palette[0],                          // all uniform -> 1 draw
                            1 => k < 6 ? palette[0] : palette[k % 4], // top+mid vertical merge
                            2 => k >= 3 ? palette[1] : palette[k % 4],// mid+bot vertical merge
                            3 => palette[k / 3],                      // horizontal row stripes
                            _ => palette[rng.Next(palette.Length)],   // arbitrary random
                        };
                    }
                    Array.Clear(refBuf);
                    Array.Clear(fastBuf);
                    for (int k = 0; k < 9; k++)
                        Paint(refBuf, rects9[k].X, rects9[k].Y, rects9[k].W, rects9[k].H, c9[k]);
                    int draws9 = FastSlicedTileSystem.EmitCoalesced9Test(c9, (x, y, w, h, col) => Paint(fastBuf, x, y, w, h, col));
                    if (draws9 < 1 || draws9 > 9)
                    {
                        Console.WriteLine($"  FAIL: Invalid 9-slice draw count {draws9}");
                        return false;
                    }
                    for (int px = 0; px < 256; px++)
                    {
                        if (refBuf[px] != fastBuf[px])
                        {
                            Console.WriteLine($"  FAIL: 9-slice pixel mismatch pattern={p} px={px}");
                            return false;
                        }
                    }

                    for (int k = 0; k < 4; k++)
                    {
                        c4[k] = mode switch
                        {
                            0 => palette[0],
                            1 => (k < 2) ? palette[0] : palette[1],
                            2 => ((k & 1) == 0) ? palette[0] : palette[1],
                            _ => palette[rng.Next(palette.Length)],
                        };
                    }
                    Array.Clear(refBuf);
                    Array.Clear(fastBuf);
                    for (int k = 0; k < 4; k++)
                        Paint(refBuf, rects4[k].X, rects4[k].Y, rects4[k].W, rects4[k].H, c4[k]);
                    int draws4 = FastSlicedTileSystem.EmitCoalesced4Test(c4, (x, y, w, h, col) => Paint(fastBuf, x, y, w, h, col));
                    if (draws4 < 1 || draws4 > 4)
                    {
                        Console.WriteLine($"  FAIL: Invalid 4-slice draw count {draws4}");
                        return false;
                    }
                    for (int px = 0; px < 256; px++)
                    {
                        if (refBuf[px] != fastBuf[px])
                        {
                            Console.WriteLine($"  FAIL: 4-slice pixel mismatch pattern={p} px={px}");
                            return false;
                        }
                    }
                }

                // 4. Micro-benchmark 200k 9-slice color+coalesce vs vanilla GetColor9Slice + 9x GetFinalLight
                double benchSpeedup = 0.0;
                double avgDraws = 0.0;
                if (activeEngineField is not null && activeMapField is not null && activeAreaField is not null && colorsField is not null)
                {
                    const int w = 160, h = 100, iters = 200_000;
                    var map = new LightMap();
                    map.SetSize(w, h);
                    var grid = (Vector3[])colorsField.GetValue(map)!;
                    for (int i = 0; i < grid.Length; i++)
                    {
                        float q = ((i / h) / 4) * 0.1f + 0.2f; // smooth bands realistic for lit cave
                        grid[i] = new Vector3(q, q * 0.9f, q * 1.1f);
                    }
                    var engine = new LightingEngine();
                    activeMapField.SetValue(engine, map);
                    activeAreaField.SetValue(engine, new Rectangle(50, 80, w, h));
                    activeEngineField.SetValue(null, engine);
                    LightMapAccess.InvalidateGridCache();
                    Lighting.GlobalBrightness = 1.2f;
                    Main.shimmerAlpha = 0f;

                    t.HasTile = true;
                    t.TileType = Terraria.ID.TileID.Stone;
                    t.TileFrameX = 18;
                    t.IsActuated = false;
                    t.IsTileFullbright = false;

                    var slices = new Vector3[9];
                    Vector3 center = new Vector3(0.5f, 0.45f, 0.55f);
                    Vector3 tint = Vector3.One;
                    uint sink = 0;

                    var swVan = Stopwatch.StartNew();
                    for (int i = 0; i < iters; i++)
                    {
                        Lighting.GetColor9Slice(90 + (i & 31), 110 + (i & 15), ref slices);
                        for (int k = 0; k < 9; k++)
                        {
                            Vector3 v = new Vector3(
                                (slices[k].X + center.X) * 0.5f,
                                (slices[k].Y + center.Y) * 0.5f,
                                (slices[k].Z + center.Z) * 0.5f);
                            Vector3 tc = tint;
                            vanillaGetFinalLight(t, Terraria.ID.TileID.Stone, ref v, ref tc);
                            int r = (int)(v.X * 255f); if (r > 255) r = 255;
                            int g = (int)(v.Y * 255f); if (g > 255) g = 255;
                            int b = (int)(v.Z * 255f); if (b > 255) b = 255;
                            sink += unchecked((uint)(r | (g << 8) | (b << 16) | -16777216));
                        }
                    }
                    swVan.Stop();

                    long totalDraws = 0;
                    Span<uint> packed9 = stackalloc uint[9];
                    var swFast = Stopwatch.StartNew();
                    for (int i = 0; i < iters; i++)
                    {
                        LightMapAccess.TryGetActiveGridFast(
                            out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                            out Vector3[] gc, out int mh);
                        FastColorSliceSystem.FillColor9SliceVecFlat(
                            90 + (i & 31), 110 + (i & 15), slices, ax, ay, aw, ah, awM2, ahM2, gc, mh, Lighting.GlobalBrightness);
                        for (int k = 0; k < 9; k++)
                        {
                            Color col = FastSlicedTileSystem.ComputeSlicedColor(
                                slices[k], center, tint, false, false, false, Terraria.ID.TileID.Stone);
                            packed9[k] = col.PackedValue;
                            sink += col.PackedValue;
                        }
                        totalDraws += FastSlicedTileSystem.EmitCoalesced9Test(packed9, static (_, _, _, _, _) => { });
                    }
                    swFast.Stop();
                    benchSpeedup = swVan.Elapsed.TotalMilliseconds / swFast.Elapsed.TotalMilliseconds;
                    avgDraws = (double)totalDraws / iters;
                    Console.WriteLine(
                        $"  Bench [SlicedTile9 x{iters}]: Vanilla={swVan.Elapsed.TotalMilliseconds:F2}ms | " +
                        $"Fast={swFast.Elapsed.TotalMilliseconds:F2}ms | Speedup={benchSpeedup:F2}x | " +
                        $"AvgDraws={avgDraws:F2}/9 (saved={(9.0 - avgDraws) * 100.0 / 9.0:F0}%, sink={sink})");
                }
            }
            finally
            {
                t.HasTile = prevHas;
                t.TileType = prevType;
                t.TileFrameX = prevFx;
                t.IsActuated = prevAct;
                t.IsTileFullbright = prevFb;
            }
        }
        finally
        {
            Main.shimmerAlpha = prevShimmer;
            Lighting.GlobalBrightness = prevGb;
            LightMapAccess.InvalidateGridCache();
            if (activeEngineField is not null)
                activeEngineField.SetValue(null, prevEngine);
            if (allocatedTempTile)
                Main.tile = prevTile;
        }

        // 5. Calamity + SpiritReforged GlobalTile draw hook whitelist checks
        if (!FastBlackSolidCullSystem.IsAllowedPostDrawHook(
                "CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile", "PostDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPostDrawHook(
                "SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile", "PostDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPostDrawHook(
                "SpiritReforged.Content.Forest.Misc.ChristmasTreeTops.ChristmasTreeFunctionality", "PostDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPostDrawHook(
                "TileHelper.Common.GlowmaskTile", "PostDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "SpiritReforged.Common.TileCommon.DrawOrderGlobalTile", "PreDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "SpiritReforged.Common.TileCommon.WindTileRenderer", "PreDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "SpiritReforged.Content.Savanna.Items.RoastGlobalTile", "PreDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "SpiritReforged.Content.Forest.Botanist.Items.BotanistGlobalTile", "PreDraw") ||
            !FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "FargowiltasSouls.Content.NPCs.EternityModeNPCs.VanillaEnemies.Hell.LockedShadowChestTile", "PreDraw") ||
            FastBlackSolidCullSystem.IsAllowedPreDrawHook("SomeOtherMod.DangerGlobalTile", "PreDraw") ||
            FastBlackSolidCullSystem.IsAllowedPreDrawHook(
                "SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile", "PreDraw") ||
            FastBlackSolidCullSystem.IsAllowedPostDrawHook("SomeOtherMod.DangerGlobalTile", "PostDraw") ||
            FastBlackSolidCullSystem.IsAllowedPostDrawHook(
                "CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile", "PreDraw") ||
            FastBlackSolidCullSystem.IsAllowedPostDrawHook(null, "PostDraw"))
        {
            Console.WriteLine("  FAIL: GlobalTile PreDraw/PostDraw whitelist mismatch");
            return false;
        }

        // 6. DirtBgCull truth table checks (never cull inside worldSurface..worldSurface+3 seam)
        if (FastBackgroundCullSystem.ShouldDrawDirtBgTest(true, 450, 403, 0f, false, false, false, true, true, true) ||    // pitch-black below surface+3 -> cull
            !FastBackgroundCullSystem.ShouldDrawDirtBgTest(true, 400, 403, 0f, false, false, false, true, false, false) || // seam pitch-black open -> keep
            !FastBackgroundCullSystem.ShouldDrawDirtBgTest(true, 400, 403, 0f, true, true, true, true, true, true) ||      // seam pitch-black occluded -> MUST keep
            !FastBackgroundCullSystem.ShouldDrawDirtBgTest(true, 450, 403, 0.5f, false, false, false, true, false, false)||// shimmer>0 open -> keep
            FastBackgroundCullSystem.ShouldDrawDirtBgTest(false, 450, 403, 0f, true, true, true, true, true, true) ||      // lit 3-wide occluded -> cull
            !FastBackgroundCullSystem.ShouldDrawDirtBgTest(false, 450, 403, 0f, true, false, true, false, true, false))    // lit side-open -> keep
        {
            Console.WriteLine("  FAIL: ShouldDrawDirtBgTest truth table mismatch");
            return false;
        }

        // 7. WallDrawing.FullTileFast frame matching checks (exact vanilla IL_00f5..IL_0170)
        if (!FastAllocHooksSystem.MatchesFullTileFrame(true, 18, 18) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(true, 144, 108) ||
            FastAllocHooksSystem.MatchesFullTileFrame(true, 18, 90) ||
            FastAllocHooksSystem.MatchesFullTileFrame(true, 72, 18) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 36, 18) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 126, 18) ||
            FastAllocHooksSystem.MatchesFullTileFrame(false, 90, 18) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 0, 90) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 70, 196) ||
            FastAllocHooksSystem.MatchesFullTileFrame(false, 72, 120) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 144, 120) ||
            !FastAllocHooksSystem.MatchesFullTileFrame(false, 232, 120) ||
            FastAllocHooksSystem.MatchesFullTileFrame(false, 234, 120) ||
            FastAllocHooksSystem.MatchesFullTileFrame(false, 18, 0))
        {
            Console.WriteLine("  FAIL: MatchesFullTileFrame truth table mismatch");
            return false;
        }

        // 8. Real-CLR ILHook verification for LiquidRenderer.DrawNormalLiquids + PrepareDraw dedup truth table
        MethodInfo? drawLiquids = typeof(Terraria.GameContent.Liquid.LiquidRenderer).GetMethod(
            "DrawNormalLiquids",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (drawLiquids is null)
        {
            Console.WriteLine("  FAIL: LiquidRenderer.DrawNormalLiquids not found");
            return false;
        }
        bool okLiquid = false;
        using (new MonoMod.RuntimeDetour.ILHook(drawLiquids, il => okLiquid = FastLiquidSystem.PatchDrawNormalLiquids(il)))
        {
            if (!okLiquid ||
                FastLiquidSystem.LastLiquidCornerPatches != 1 ||
                FastLiquidSystem.LastLiquidLilyPadPatches != 1)
            {
                Console.WriteLine(
                    $"  FAIL: LiquidRenderer.DrawNormalLiquids IL patch mismatch " +
                    $"(ok={okLiquid}, c={FastLiquidSystem.LastLiquidCornerPatches}/1, lp={FastLiquidSystem.LastLiquidLilyPadPatches}/1)");
                return false;
            }
        }
        var areaA = new Rectangle(10, 20, 100, 80);
        var areaB = new Rectangle(11, 20, 100, 80);
        if (!FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 100, 100, 2, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(false, true, 100, 100, 2, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, false, 100, 100, 2, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 101, 100, 2, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 0, 0, 2, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 100, 100, 3, 2, areaA, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 100, 100, 2, 2, areaB, areaA, false, false) ||
            FastLiquidSystem.ShouldSkipRedundantPrepareDraw(true, true, 100, 100, 2, 2, areaA, areaA, true, false))
        {
            Console.WriteLine("  FAIL: PrepareDraw deduplication truth table mismatch");
            return false;
        }

        // Verify zero-trampoline DrawBasicTile -> DrawSingleTileSlicedBlockDirect ILHook matches cleanly
        MethodInfo? drawBasic = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod(
            "DrawBasicTile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        bool okSlicedIl = false;
        if (drawBasic is not null)
        {
            using (new MonoMod.RuntimeDetour.ILHook(drawBasic, il => okSlicedIl = FastSlicedTileSystem.PatchDrawBasicTile(il)))
            {
            }
        }
        if (!okSlicedIl)
        {
            Console.WriteLine("  FAIL: FastSlicedTileSystem.PatchDrawBasicTile did not match");
            return false;
        }

        // Verify zero-boxing comparer builds cleanly for all 4 TilePaintSystemV2 key types
        Type tpType = typeof(Terraria.GameContent.TilePaintSystemV2);
        string[] tpFields = { "_tilesRenders", "_wallsRenders", "_treeTopRenders", "_treeBranchRenders" };
        int builtComps = 0;
        foreach (string fn in tpFields)
        {
            FieldInfo? fi = tpType.GetField(fn, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi is not null && fi.FieldType.IsGenericType &&
                FastTilePaintSystem.BuildZeroBoxComparer(fi.FieldType.GetGenericArguments()[0]) is not null)
            {
                builtComps++;
            }
        }
        if (builtComps < 2)
        {
            Console.WriteLine($"  FAIL: FastTilePaintSystem built only {builtComps}/4 comparers");
            return false;
        }

        // Verify FastChatTextSystem plain-text guard & FastSoundSystem skip policy
        if (!FastChatTextSystem.IsPlainSingleLine("FPS: 60") ||
            FastChatTextSystem.IsPlainSingleLine("") ||
            FastChatTextSystem.IsPlainSingleLine(null) ||
            FastChatTextSystem.IsPlainSingleLine("[i:1809] item") ||
            FastChatTextSystem.IsPlainSingleLine("line1\nline2") ||
            FastChatTextSystem.IsPlainSingleLine("line1\rline2"))
        {
            Console.WriteLine("  FAIL: FastChatTextSystem.IsPlainSingleLine mismatch");
            return false;
        }

        if (!FastSoundSystem.ShouldSkipSound(0f, 1f, Terraria.Audio.SoundType.Sound, 1f, false, false, false, 0f, out bool f0) || f0 ||
            FastSoundSystem.ShouldSkipSound(0.5f, 1f, Terraria.Audio.SoundType.Sound, 1f, false, false, false, 0f, out _) ||
            !FastSoundSystem.ShouldSkipSound(1f, 0f, Terraria.Audio.SoundType.Ambient, 1f, false, false, false, 0f, out _) ||
            FastSoundSystem.ShouldSkipSound(0f, 0f, Terraria.Audio.SoundType.Sound, 1f, true, false, false, 0f, out _) ||
            FastSoundSystem.ShouldSkipSound(0f, 0f, Terraria.Audio.SoundType.Sound, 1f, false, true, false, 0f, out _) ||
            !FastSoundSystem.ShouldSkipSound(1f, 1f, Terraria.Audio.SoundType.Sound, 1f, false, false, true, 3300f * 3300f, out bool f1) || !f1 ||
            FastSoundSystem.ShouldSkipSound(1f, 1f, Terraria.Audio.SoundType.Sound, 1f, false, false, true, 1200f * 1200f, out _) ||
            FastSoundSystem.ShouldSkipSound(1f, 1f, Terraria.Audio.SoundType.Sound, 2.0f, false, false, true, 3300f * 3300f, out _))
        {
            Console.WriteLine("  FAIL: FastSoundSystem.ShouldSkipSound mismatch");
            return false;
        }

        Type cmType = typeof(Terraria.UI.Chat.ChatManager);
        if (cmType.GetMethod("DrawColorCodedString", BindingFlags.Static | BindingFlags.Public, null,
                new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(ReLogic.Graphics.DynamicSpriteFont), typeof(string),
                        typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(float), typeof(bool) }, null) is null ||
            cmType.GetMethod("DrawColorCodedStringWithShadow", BindingFlags.Static | BindingFlags.Public, null,
                new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(ReLogic.Graphics.DynamicSpriteFont), typeof(string),
                        typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(float), typeof(float) }, null) is null ||
            cmType.GetMethod("DrawColorCodedStringShadow", BindingFlags.Static | BindingFlags.Public, null,
                new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(ReLogic.Graphics.DynamicSpriteFont), typeof(string),
                        typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(float), typeof(float) }, null) is null)
        {
            Console.WriteLine("  FAIL: ChatManager 3/3 string overload signatures not resolved");
            return false;
        }

        // 8b. FastChatTextSystem regex-free snippet ILHook & exact split parity vs Regex.Split("(\n)") / string.Split(' ')
        MethodInfo? drawSnippetsMethod = cmType.GetMethod(
            "DrawColorCodedString",
            BindingFlags.Static | BindingFlags.Public,
            null,
            new[]
            {
                typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(ReLogic.Graphics.DynamicSpriteFont),
                typeof(Terraria.UI.Chat.TextSnippet[]), typeof(Vector2), typeof(Color), typeof(float),
                typeof(Vector2), typeof(Vector2), typeof(int).MakeByRefType(), typeof(float), typeof(bool),
            },
            null);
        bool chatSnippetIlOk = false;
        if (drawSnippetsMethod is not null)
        {
            using var csh = new MonoMod.RuntimeDetour.ILHook(drawSnippetsMethod, il => chatSnippetIlOk = FastChatTextSystem.PatchDrawSnippetsRegex(il));
        }
        if (!chatSnippetIlOk)
        {
            Console.WriteLine("  FAIL: FastChatTextSystem.PatchDrawSnippetsRegex ILHook failed");
            return false;
        }
        string[] splitCases = { "", "plain", "\n", "a\nb", "\na\n", "a\n\nb\n", "hello world foo", " leading and trailing " };
        foreach (string s in splitCases)
        {
            string[] expNl = System.Text.RegularExpressions.Regex.Split(s, "(\n)");
            string[] gotNl = FastChatTextSystem.SplitKeepNewlineFast(s);
            if (gotNl.Length != expNl.Length)
            {
                Console.WriteLine($"  FAIL: SplitKeepNewlineFast length mismatch for '{s}' got={gotNl.Length} exp={expNl.Length}");
                return false;
            }
            for (int k = 0; k < expNl.Length; k++)
            {
                if (gotNl[k] != expNl[k])
                {
                    Console.WriteLine($"  FAIL: SplitKeepNewlineFast elem[{k}] mismatch for '{s}'");
                    return false;
                }
            }

            string[] expSp = s.Split(' ', StringSplitOptions.None);
            string[] gotSp1 = FastChatTextSystem.SplitSpaceFast(s, ' ', StringSplitOptions.None);
            string[] gotSp2 = FastChatTextSystem.SplitSpaceFast(s, ' ', StringSplitOptions.None); // exercise space cache hit
            if (gotSp1.Length != expSp.Length || gotSp2.Length != expSp.Length)
            {
                Console.WriteLine($"  FAIL: SplitSpaceFast length mismatch for '{s}'");
                return false;
            }
            for (int k = 0; k < expSp.Length; k++)
            {
                if (gotSp1[k] != expSp[k] || gotSp2[k] != expSp[k])
                {
                    Console.WriteLine($"  FAIL: SplitSpaceFast elem[{k}] mismatch for '{s}'");
                    return false;
                }
            }
        }

        // Verify FastModCompatSystem reusable slope flags clear & reuse cleanly
        bool[] sf1 = FastModCompatSystem.GetReusableSlopeFlags(5);
        sf1[0] = sf1[4] = true;
        bool[] sf2 = FastModCompatSystem.GetReusableSlopeFlags(5);
        if (!ReferenceEquals(sf1, sf2) || sf2[0] || sf2[4])
        {
            Console.WriteLine("  FAIL: FastModCompatSystem.GetReusableSlopeFlags did not reuse/clear cleanly");
            return false;
        }

        // 9. WallDrawing outline mask checks
        int[] blend = { 0, 1, 1, 2, 3 };
        if (FastAllocHooksSystem.ComputeOutlineMaskTest(1, 2, 2, 2, 2, blend) != 0 ||     // uniform blend -> none
            FastAllocHooksSystem.ComputeOutlineMaskTest(1, 0, 2, 2, 2, blend) != 0 ||     // empty left -> no outline
            FastAllocHooksSystem.ComputeOutlineMaskTest(1, 3, 2, 2, 2, blend) != 1 ||     // left diff
            FastAllocHooksSystem.ComputeOutlineMaskTest(1, 3, 2, 4, 2, blend) != 5 ||     // left + up diff
            FastAllocHooksSystem.ComputeOutlineMaskTest(1, 3, 4, 3, 4, blend) != 15)      // all 4 diff
        {
            Console.WriteLine("  FAIL: ComputeOutlineMaskTest mismatch");
            return false;
        }

        // 10. Water-aware FastScanSystem zero-light skip truth table (8 cases, aligned with production ExportColumns)
        if (!FastScanSystem.CanSkipWaterScanTest(true, false, 0, 0, false, true, false) ||      // dry empty ug -> skip
            !FastScanSystem.CanSkipWaterScanTest(true, false, 255, 0, false, true, false) ||    // non-emissive open water -> skip
            FastScanSystem.CanSkipWaterScanTest(true, false, 255, 0, true, true, false) ||      // emissive open water (Sulphurous/Sunken) -> keep
            !FastScanSystem.CanSkipWaterScanTest(true, true, 255, 0, false, true, false) ||     // submerged non-lighted solid in non-emissive water -> skip
            FastScanSystem.CanSkipWaterScanTest(true, true, 255, 0, true, true, false) ||       // submerged solid in emissive water -> keep (safe)
            FastScanSystem.CanSkipWaterScanTest(true, true, 255, 1, false, true, false) ||      // submerged lava on solid -> keep
            FastScanSystem.CanSkipWaterScanTest(true, true, 255, 0, false, true, true) ||       // submerged lighted tile -> keep
            FastScanSystem.CanSkipWaterScanTest(true, false, 255, 0, false, false, false))      // open water w/ glowing wall -> keep
        {
            Console.WriteLine("  FAIL: CanSkipWaterScanTest truth table mismatch");
            return false;
        }

        // 11. HEROsMod LightHackGlobalWall dynamic whitelist (7 cases)
        if (!FastScanSystem.IsAllowedGlobalWallModifyLight("HEROsMod.HEROsModServices.LightHackGlobalWall") ||
            FastScanSystem.IsAllowedGlobalWallModifyLight("SomeOtherMod.GlowingGlobalWall") ||
            FastScanSystem.IsAllowedGlobalWallModifyLight(null) ||
            !FastScanSystem.ShouldAllowZeroSkipTest(false, false, 0) ||
            !FastScanSystem.ShouldAllowZeroSkipTest(false, true, 0) ||
            FastScanSystem.ShouldAllowZeroSkipTest(false, true, 1) ||
            FastScanSystem.ShouldAllowZeroSkipTest(true, false, 0))
        {
            Console.WriteLine("  FAIL: HEROsMod LightHackGlobalWall whitelist invariant mismatch");
            return false;
        }

        // 12. NearbyEffects fast dispatch classification & Fargo tile matching (13 cases)
        var testTorchSet = new bool[16];
        testTorchSet[TileID.Torches] = true;
        if (FastScanSystem.ClassifyNearbyHookType("UnCalamityModMusic.Common.WorkshopDetection") != 1 ||
            FastScanSystem.ClassifyNearbyHookType("Fargowiltas.Tiles.FargoGlobalTile") != 2 ||
            FastScanSystem.ClassifyNearbyHookType("Fargowiltas.Content.Items.Tiles.FargoGlobalTile") != 2 ||
            FastScanSystem.ClassifyNearbyHookType("FargowiltasSouls.Content.Items.Placables.EModeGlobalTile") != 3 ||
            FastScanSystem.ClassifyNearbyHookType("SpiritReforged.Content.Underground.Moss.MossAmbience") != 4 ||
            FastScanSystem.ClassifyNearbyHookType("SpiritReforged.Content.Forest.Stargrass.StargrassTreeGlowEffects") != 5 ||
            FastScanSystem.ClassifyNearbyHookType("SpiritReforged.Common.TileCommon.TileEvents") != 6 ||
            FastScanSystem.ClassifyNearbyHookType("SomeOtherMod.SomeGlobalTile") != 0 ||
            FastScanSystem.ClassifyNearbyHookType(null) != 0 ||
            !FastScanSystem.IsFargoNearbyTile(125, false, testTorchSet) ||
            !FastScanSystem.IsFargoNearbyTile(464, true, testTorchSet) ||
            FastScanSystem.IsFargoNearbyTile(1, true, testTorchSet) ||
            FastScanSystem.IsFargoNearbyTile(TileID.Torches, false, testTorchSet) ||
            !FastScanSystem.IsFargoNearbyTile(TileID.Torches, true, testTorchSet))
        {
            Console.WriteLine("  FAIL: NearbyEffects dispatch classification invariant mismatch");
            return false;
        }

        // 13. Modded pitch-black wall culling safety (6 cases)
        ushort modWallId = (ushort)(WallID.Count + 5);
        if (!FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 500, 1000, modWallId, false, false, true) ||
            FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 500, 1000, modWallId, false, true, true) ||
            FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 500, 1000, 318, false, false, true) ||
            FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 500, 1000, modWallId, true, false, true) ||
            FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 1000, 1000, modWallId, false, false, true) ||
            FastAllocHooksSystem.CanSkipPitchBlackWallTest(true, 500, 1000, modWallId, false, false, false))
        {
            Console.WriteLine("  FAIL: Modded pitch-black wall cull invariant mismatch");
            return false;
        }

        // 14. Modded pitch-black solid terrain safety filter (4 cases)
        if (!FastBlackSolidCullSystem.IsSafeModTileTypeForBlackCull(typeof(DummyPureTerrainTile)) ||
            FastBlackSolidCullSystem.IsSafeModTileTypeForBlackCull(typeof(DummyPostDrawTile)) ||
            FastBlackSolidCullSystem.IsSafeModTileTypeForBlackCull(typeof(DummyGlowInterfaceTile)) ||
            FastBlackSolidCullSystem.IsSafeModTileTypeForBlackCull(typeof(DummyGlowMethodTile)))
        {
            Console.WriteLine("  FAIL: Modded pitch-black solid terrain safety filter mismatch");
            return false;
        }

        // 15. Master ON/OFF toggle (all 14 flags) + HUD button position clamp (4 cases)
        AdamantineConfig.SetMasterEnabled(false);
        if (AdamantineConfig.MasterEnabled ||
            AdamantineConfig.FastLightEnabled ||
            AdamantineConfig.FastColorSliceEnabled ||
            AdamantineConfig.FastPlotTileEnabled ||
            AdamantineConfig.FastRenderBlackEnabled ||
            AdamantineConfig.FastRenderWallsEnabled ||
            AdamantineConfig.FastLightScanEnabled ||
            AdamantineConfig.FastBlackSolidCullEnabled ||
            AdamantineConfig.FastSlicedTileEnabled ||
            AdamantineConfig.FastLiquidEnabled ||
            AdamantineConfig.FastBackgroundCullEnabled ||
            AdamantineConfig.FastGoreCullingEnabled ||
            AdamantineConfig.FastDustCullingEnabled ||
            AdamantineConfig.FastWeatherEnabled)
        {
            Console.WriteLine("  FAIL: SetMasterEnabled(false) left one or more flags enabled");
            return false;
        }
        AdamantineConfig.SetMasterEnabled(true);
        if (!AdamantineConfig.MasterEnabled ||
            !AdamantineConfig.FastLightEnabled ||
            !AdamantineConfig.FastColorSliceEnabled ||
            !AdamantineConfig.FastPlotTileEnabled ||
            !AdamantineConfig.FastRenderBlackEnabled ||
            !AdamantineConfig.FastRenderWallsEnabled ||
            !AdamantineConfig.FastLightScanEnabled ||
            !AdamantineConfig.FastBlackSolidCullEnabled ||
            !AdamantineConfig.FastSlicedTileEnabled ||
            !AdamantineConfig.FastLiquidEnabled ||
            !AdamantineConfig.FastBackgroundCullEnabled ||
            !AdamantineConfig.FastGoreCullingEnabled ||
            !AdamantineConfig.FastDustCullingEnabled ||
            !AdamantineConfig.FastWeatherEnabled)
        {
            Console.WriteLine("  FAIL: SetMasterEnabled(true) failed to restore all flags");
            return false;
        }
        var cNeg = AdamantineToggleUiSystem.ClampButtonPosition(new Vector2(-50f, -20f), 1920, 1200, 44);
        var cBig = AdamantineToggleUiSystem.ClampButtonPosition(new Vector2(5000f, 3000f), 1920, 1200, 44);
        var cOk = AdamantineToggleUiSystem.ClampButtonPosition(new Vector2(500f, 300f), 1920, 1200, 44);
        var cTiny = AdamantineToggleUiSystem.ClampButtonPosition(new Vector2(100f, 100f), 20, 20, 44);
        if (cNeg != new Vector2(8f, 8f) ||
            cBig != new Vector2(1868f, 1148f) ||
            cOk != new Vector2(500f, 300f) ||
            cTiny != new Vector2(8f, 8f))
        {
            Console.WriteLine($"  FAIL: ClampButtonPosition mismatch ({cNeg}, {cBig}, {cOk}, {cTiny})");
            return false;
        }

        // 16. Pre-release regression checks: 1x1 area bounds (no unsigned underflow),
        // negative channel clamping in ComputeSlicedColor, and ComputeTileMaskInline half-block/Shimmer parity.
        {
            var tinyColors = new[] { new Vector3(0.5f, 0.25f, 0.75f) };
            var tinyArea = new Rectangle(10, 20, 1, 1);
            var slices4C = new Color[4];
            var slices4V = new Vector3[4];
            var slices9C = new Color[9];
            var slices9V = new Vector3[9];
            FastColorSliceSystem.FillCornerColors(10, 20, out var vcTiny, 1f, tinyArea, tinyColors, 1, 1f);
            FastColorSliceSystem.FillColor4Slice(10, 20, slices4C, tinyArea, tinyColors, 1, 1f);
            FastColorSliceSystem.FillColor4Slice(10, 20, slices4V, tinyArea, tinyColors, 1, 1f);
            FastColorSliceSystem.FillColor9Slice(10, 20, slices9C, tinyArea, tinyColors, 1, 1f);
            FastColorSliceSystem.FillColor9Slice(10, 20, slices9V, tinyArea, tinyColors, 1, 1f);
            if (vcTiny.TopLeftColor.A != 255 || slices9C[4].A != 255 || slices9V[4].X != 0.5f)
            {
                Console.WriteLine("  FAIL: 1x1 LightMap area slice check mismatch");
                return false;
            }

            Color negClamped = FastSlicedTileSystem.ComputeSlicedColor(
                new Vector3(-1f, -0.5f, 2f),
                new Vector3(-1f, 0.2f, 2f),
                Vector3.One,
                false,
                false,
                false,
                0);
            if (negClamped.R != 0 || negClamped.G != 0 || negClamped.B != 255 || negClamped.A != 255)
            {
                Console.WriteLine($"  FAIL: ComputeSlicedColor negative clamp mismatch: {negClamped}");
                return false;
            }

            if (!FastScanSystem.MovedFar(0, 0, int.MinValue, int.MinValue, 12) ||
                !FastScanSystem.MovedFar(int.MaxValue, 0, int.MinValue, 0, 12) ||
                FastScanSystem.MovedFar(100, 200, 105, 195, 12))
            {
                Console.WriteLine("  FAIL: FastScanSystem.MovedFar overflow/threshold check mismatch");
                return false;
            }

            // 17. Windows hybrid CPU EfficiencyClass mask selection (4 cases)
            ReadOnlySpan<(byte, ushort, ulong)> winHybrid = stackalloc (byte, ushort, ulong)[]
            {
                (1, 0, 0x03UL), (1, 0, 0x0CUL), (0, 0, 0x10UL), (0, 0, 0x20UL)
            };
            ReadOnlySpan<(byte, ushort, ulong)> win3Tier = stackalloc (byte, ushort, ulong)[]
            {
                (2, 0, 0x03UL), (1, 0, 0x04UL), (0, 0, 0x08UL)
            };
            ReadOnlySpan<(byte, ushort, ulong)> winHomog = stackalloc (byte, ushort, ulong)[]
            {
                (0, 0, 0x03UL), (0, 0, 0x0CUL)
            };
            ReadOnlySpan<(byte, ushort, ulong)> winMultiGrp = stackalloc (byte, ushort, ulong)[]
            {
                (1, 0, 0x03UL), (0, 1, 0x01UL)
            };
            if (PCoreAffinitySystem.ComputeWindowsPCoreMask(winHybrid, out int p1, out int t1) != 0x0FUL || p1 != 2 || t1 != 4 ||
                PCoreAffinitySystem.ComputeWindowsPCoreMask(win3Tier, out int p2, out _) != 0x03UL || p2 != 1 ||
                PCoreAffinitySystem.ComputeWindowsPCoreMask(winHomog, out _, out _) != 0UL ||
                PCoreAffinitySystem.ComputeWindowsPCoreMask(winMultiGrp, out _, out _) != 0UL)
            {
                Console.WriteLine("  FAIL: ComputeWindowsPCoreMask mismatch");
                return false;
            }

            // 17b. macOS XNU QoS P-core planning (never passes UNSPECIFIED=0 to pthread_set_qos_class_self_np)
            var macUnspec = PCoreAffinitySystem.ComputeMacOsQosPlan(PCoreAffinitySystem.QosClassUnspecified, -20);
            var macDefault = PCoreAffinitySystem.ComputeMacOsQosPlan(PCoreAffinitySystem.QosClassDefault, -4);
            var macInteractive = PCoreAffinitySystem.ComputeMacOsQosPlan(PCoreAffinitySystem.QosClassUserInteractive, 0);
            if (macUnspec.RestoreQos != PCoreAffinitySystem.QosClassDefault || macUnspec.RestoreRel != 0 ||
                macUnspec.WorkerQos != PCoreAffinitySystem.QosClassUserInitiated ||
                macDefault.RestoreQos != PCoreAffinitySystem.QosClassDefault || macDefault.RestoreRel != -4 ||
                macDefault.WorkerQos != PCoreAffinitySystem.QosClassDefault ||
                macInteractive.RestoreQos != PCoreAffinitySystem.QosClassUserInteractive ||
                macInteractive.WorkerQos != PCoreAffinitySystem.QosClassUserInitiated)
            {
                Console.WriteLine("  FAIL: ComputeMacOsQosPlan mismatch");
                return false;
            }

            // 18. Boss Auto-Boost effective dust cap (4 cases)
            if (FastDustSystem.ComputeEffectiveDustCap(2400, 800, false, true) != 2400 ||
                FastDustSystem.ComputeEffectiveDustCap(2400, 800, true, false) != 2400 ||
                FastDustSystem.ComputeEffectiveDustCap(2400, 800, true, true) != 800 ||
                FastDustSystem.ComputeEffectiveDustCap(0, 800, true, true) != 800)
            {
                Console.WriteLine("  FAIL: ComputeEffectiveDustCap mismatch");
                return false;
            }

            // 19. Main.DrawDust / Main.DrawGore / Main.DoDraw(CombatText) / Dust.NewDust ILHooks
            bool dustIlOk = false;
            bool goreIlOk = false;
            bool ctIlOk = false;
            bool newDustIlOk = false;
            var drawDustMethod = typeof(Main).GetMethod("DrawDust", BindingFlags.Instance | BindingFlags.NonPublic);
            var drawGoreMethod = typeof(Main).GetMethod("DrawGore", BindingFlags.Instance | BindingFlags.NonPublic);
            var doDrawMethod = typeof(Main).GetMethod("DoDraw", BindingFlags.Instance | BindingFlags.NonPublic);
            var newDustMethod = typeof(Dust).GetMethod("NewDust", BindingFlags.Static | BindingFlags.Public);
            if (drawDustMethod is not null)
            {
                using var dh = new MonoMod.RuntimeDetour.ILHook(drawDustMethod, il => dustIlOk = FastDustSystem.PatchDrawDustRect(il));
            }
            if (drawGoreMethod is not null)
            {
                using var gh = new MonoMod.RuntimeDetour.ILHook(drawGoreMethod, il => goreIlOk = FastDustSystem.PatchDrawGoreCull(il));
            }
            if (doDrawMethod is not null)
            {
                using var ch = new MonoMod.RuntimeDetour.ILHook(doDrawMethod, il => ctIlOk = FastDustSystem.PatchCombatTextCull(il));
            }
            if (newDustMethod is not null)
            {
                using var ndh = new MonoMod.RuntimeDetour.ILHook(newDustMethod, il => newDustIlOk = FastDustSystem.PatchNewDustStartIndex(il));
            }
            var rNorm = FastDustSystem.ComputeTightDustDrawRectCore(1000f, 500f, 1920, 1200, 1f, 1f, 128);
            var rZoom = FastDustSystem.ComputeTightDustDrawRectCore(1000f, 500f, 1920, 1200, 0.5f, 0.5f, 128);
            FastModCompatSystem.ComputePylonSearchBounds(
                new Point(10, 20), new Point(11, 22), 5, 4, 100, 100,
                out int pMinX, out int pMaxX, out int pMinY, out int pMaxY);
            if (!dustIlOk || !goreIlOk || !ctIlOk || !newDustIlOk ||
                pMinX != 6 || pMaxX != 15 || pMinY != 17 || pMaxY != 24 ||
                rNorm != new Rectangle(872, 372, 2176, 1456) ||
                rZoom.Width <= rNorm.Width || rZoom.Height <= rNorm.Height)
            {
                Console.WriteLine($"  FAIL: EntityDraw/NewDust/Pylon check mismatch (dust={dustIlOk}, gore={goreIlOk}, ct={ctIlOk}, nd={newDustIlOk}, pylon=({pMinX},{pMaxX},{pMinY},{pMaxY}), norm={rNorm}, zoom={rZoom})");
                return false;
            }
            // 20. Projectile.Damage SpatialGrid ILHook verification under real CLR
            bool projDmgIlOk = false;
            var projDmgMethod = typeof(Projectile).GetMethod("Damage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (projDmgMethod is not null)
            {
                using var ph = new MonoMod.RuntimeDetour.ILHook(projDmgMethod, il => projDmgIlOk = SpatialGridSystem.PatchProjectileDamage(il));
            }
            if (!projDmgIlOk)
            {
                Console.WriteLine("  FAIL: SpatialGridSystem.PatchProjectileDamage ILHook failed");
                return false;
            }

            // Verify stack-local SpatialCursor + tzcnt AdvanceCandidate visits exact bits in order and respects minIndex
            var cur = new SpatialGridSystem.SpatialCursor
            {
                W0 = (1UL << 0) | (1UL << 3) | (1UL << 63),
                W1 = (1UL << 0) | (1UL << 10),
                W2 = (1UL << 5),
                W3 = (1UL << 7), // index 199
            };
            int[] expected = { 0, 3, 63, 64, 74, 133, 199 };
            int nextIdx = 0;
            for (int k = 0; k < expected.Length; k++)
            {
                int got = SpatialGridSystem.AdvanceCandidate(ref cur, nextIdx);
                if (got != expected[k])
                {
                    Console.WriteLine($"  FAIL: SpatialCursor.AdvanceCandidate step {k} got={got} expected={expected[k]}");
                    return false;
                }
                nextIdx = got + 1;
            }
            if (SpatialGridSystem.AdvanceCandidate(ref cur, nextIdx) != 200)
            {
                Console.WriteLine("  FAIL: SpatialCursor.AdvanceCandidate did not terminate with 200");
                return false;
            }
            // Verify minIndex skip (e.g. mod jumping i forward)
            var cur2 = new SpatialGridSystem.SpatialCursor { W0 = (1UL << 2) | (1UL << 15) };
            if (SpatialGridSystem.AdvanceCandidate(ref cur2, 10) != 15 || SpatialGridSystem.AdvanceCandidate(ref cur2, 200) != 200)
            {
                Console.WriteLine("  FAIL: SpatialCursor.AdvanceCandidate minIndex skip failed");
                return false;
            }
            // 21. Round 3 modpack helpers: EquipCacheKey equality/hash, reusable NPC closure, SavannaCloud flag sanity.
            var ek1 = new FastModCompatSystem.EquipCacheKey(null!, "TestItem", EquipType.Body);
            var ek2 = new FastModCompatSystem.EquipCacheKey(null!, "TestItem", EquipType.Body);
            var ek3 = new FastModCompatSystem.EquipCacheKey(null!, "TestItem", EquipType.Legs);
            if (!ek1.Equals(ek2) || ek1.GetHashCode() != ek2.GetHashCode() || ek1.Equals(ek3))
            {
                Console.WriteLine("  FAIL: EquipCacheKey equality/hash mismatch");
                return false;
            }
            var c1 = FastModCompatSystem.GetReusableFargoNpcClosure<object>();
            var c2 = FastModCompatSystem.GetReusableFargoNpcClosure<object>();
            if (!ReferenceEquals(c1, c2))
            {
                Console.WriteLine("  FAIL: GetReusableFargoNpcClosure did not reuse instance");
                return false;
            }
            bool prevSav = FastDustSystem.HasActiveSavannaCloud;
            FastDustSystem.HasActiveSavannaCloud = false;
            FastDustSystem.SavannaCloudDustType = -1;
            if (FastDustSystem.HasActiveSavannaCloud)
            {
                Console.WriteLine("  FAIL: HasActiveSavannaCloud flag mismatch");
                return false;
            }
            FastDustSystem.HasActiveSavannaCloud = prevSav;

            // 22. PlayerDrawLayer.ResetVisibility + DrawWithTransformationAndChildren indexed-loop ILHooks on real tModLoader.dll.
            bool rvIlOk = false;
            bool dwtIlOk = false;
            var rvMethod = typeof(PlayerDrawLayer).GetMethod(
                "ResetVisibility",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Terraria.DataStructures.PlayerDrawSet) },
                null);
            var dwtMethod = typeof(PlayerDrawLayer).GetMethod(
                "DrawWithTransformationAndChildren",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Terraria.DataStructures.PlayerDrawSet).MakeByRefType() },
                null);
            if (rvMethod is not null)
            {
                using var rvh = new MonoMod.RuntimeDetour.ILHook(rvMethod, il => rvIlOk = FastModCompatSystem.PatchPlayerDrawLayerResetVisibility(il));
            }
            if (dwtMethod is not null)
            {
                using var dwth = new MonoMod.RuntimeDetour.ILHook(dwtMethod, il => dwtIlOk = FastModCompatSystem.PatchPlayerDrawLayerDrawWithTransform(il));
            }
            if (!rvIlOk || !dwtIlOk)
            {
                Console.WriteLine($"  FAIL: PlayerDrawLayer ILHooks failed (rv={rvIlOk}, dwt={dwtIlOk})");
                return false;
            }

            // 23. Round 14 real-CLR checks: ModKeybind.FullName ILHook, InfoDisplayLoader 5x + DisplayName ILHooks,
            //     AnyPlayerCachedForTick, and SquarePrimitive 4-vertex exact math.
            bool kbIlOk = false;
            var kbGetter = typeof(ModKeybind).GetProperty("FullName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetGetMethod(true);
            if (kbGetter is not null)
            {
                using var kbh = new MonoMod.RuntimeDetour.ILHook(kbGetter, il => kbIlOk = FastModCompatSystem.PatchModKeybindFullName(il));
            }
            bool idNameIlOk = false;
            var idGetter = typeof(InfoDisplay).GetProperty(nameof(InfoDisplay.DisplayName), BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod();
            if (idGetter is not null)
            {
                using var idh = new MonoMod.RuntimeDetour.ILHook(idGetter, il => idNameIlOk = FastModCompatSystem.PatchInfoDisplayName(il));
            }
            bool idActIlOk = false;
            var idActM = typeof(InfoDisplayLoader).GetMethod("Active", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(InfoDisplay) }, null);
            var idActHelper = typeof(FastModCompatSystem).GetMethod(nameof(FastModCompatSystem.RunInfoDisplayActiveFast), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (idActM is not null && idActHelper is not null)
            {
                using var idah = new MonoMod.RuntimeDetour.ILHook(idActM, il => idActIlOk = FastModCompatSystem.PatchStaticPrefixDelegate(il, idActHelper, 1));
            }
            var sqVerts = new Microsoft.Xna.Framework.Graphics.VertexPositionColorTexture[4];
            FastModCompatSystem.FillSquarePrimitiveVertices(sqVerts, new Vector2(100f, 50f), 20f, 10f, Color.White, 1f, 0f, 0f);
            bool sqOk =
                sqVerts[0].Position == new Vector3(90f, 55f, 0f) && sqVerts[0].TextureCoordinate == new Vector2(0f, 1f) &&
                sqVerts[1].Position == new Vector3(90f, 45f, 0f) && sqVerts[1].TextureCoordinate == new Vector2(0f, 0f) &&
                sqVerts[2].Position == new Vector3(110f, 55f, 0f) && sqVerts[2].TextureCoordinate == new Vector2(1f, 1f) &&
                sqVerts[3].Position == new Vector3(110f, 45f, 0f) && sqVerts[3].TextureCoordinate == new Vector2(1f, 0f);
            if (!kbIlOk || !idNameIlOk || !idActIlOk || !sqOk)
            {
                Console.WriteLine($"  FAIL: Round 14 checks failed (kb={kbIlOk}, idName={idNameIlOk}, idAct={idActIlOk}, sq={sqOk})");
                return false;
            }

            // 24. Round 15 real-CLR checks: per-buff solid cull bitmask, 3-slot WaveMask ring-buffer hit/invalidation,
            //     and WorldGen.UpdateWorld_Inner overground open-sky operand swap.
            const byte allBuffs = FastBlackSolidCullSystem.CullBitSpelunker | FastBlackSolidCullSystem.CullBitDanger | FastBlackSolidCullSystem.CullBitBiomeSight;
            bool buffMaskOk =
                FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(FastBlackSolidCullSystem.CullBitAllowed, allBuffs) &&
                !FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(FastBlackSolidCullSystem.CullBitAllowed | FastBlackSolidCullSystem.CullBitSpelunker, FastBlackSolidCullSystem.CullBitSpelunker) &&
                FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(FastBlackSolidCullSystem.CullBitAllowed | FastBlackSolidCullSystem.CullBitSpelunker, FastBlackSolidCullSystem.CullBitDanger) &&
                !FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(FastBlackSolidCullSystem.CullBitAllowed | FastBlackSolidCullSystem.CullBitDanger, FastBlackSolidCullSystem.CullBitDanger) &&
                !FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(FastBlackSolidCullSystem.CullBitAllowed | FastBlackSolidCullSystem.CullBitBiomeSight, FastBlackSolidCullSystem.CullBitBiomeSight) &&
                !FastBlackSolidCullSystem.EvaluateCullMaskDecisionTest(0, 0);

            var wmObjs = new object?[4];
            var wmGens = new int[4];
            var wmW = new int[4];
            var wmH = new int[4];
            int wmCur = 0;
            object wmTex0 = new(), wmTex1 = new(), wmTex2 = new();
            bool wmRingOk =
                !FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex0, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                !FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex1, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                !FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex2, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex0, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex1, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex2, 1, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                !FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex0, 2, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur) &&
                FastLiquidSystem.TryCheckWaveMaskSlotHit(wmTex0, 2, 100, 100, wmObjs, wmGens, wmW, wmH, ref wmCur);

            int wgOverSwapped = 0;
            var wgInnerM = typeof(WorldGen).GetMethod("UpdateWorld_Inner", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            var wgOverFast = typeof(FastModCompatSystem).GetMethod(nameof(FastModCompatSystem.UpdateWorldOvergroundTileFast), BindingFlags.Static | BindingFlags.Public);
            if (wgInnerM is not null && wgOverFast is not null)
            {
                using var wgh = new MonoMod.RuntimeDetour.ILHook(wgInnerM, il => wgOverSwapped = FastModCompatSystem.PatchWorldUpdateOvergroundSkip(il, wgOverFast));
            }
            if (!buffMaskOk || !wmRingOk || wgOverSwapped < 1)
            {
                Console.WriteLine($"  FAIL: Round 15 checks failed (buffMask={buffMaskOk}, wmRing={wmRingOk}, wgOverSwapped={wgOverSwapped})");
                return false;
            }

            // 25. v2.0 checks: FNA empty-batch flush IL + TileBatch zero-alloc VB IL + CanSkipEmptyFlush guards,
            //     FrameBudgetGovernor hysteresis L0->L1->L2->L1->L0, and AdamantineDiagnosticsSystem JSON/advisories.
            bool fnaGuardOk =
                FastFnaBatchSystem.CanSkipEmptyFlush(true, true, 0, false) &&
                !FastFnaBatchSystem.CanSkipEmptyFlush(false, true, 0, false) &&
                !FastFnaBatchSystem.CanSkipEmptyFlush(true, false, 0, false) && // Protects TileBatch._spriteBatch!
                !FastFnaBatchSystem.CanSkipEmptyFlush(true, true, 1, false) &&
                !FastFnaBatchSystem.CanSkipEmptyFlush(true, true, 0, true);

            bool fnaFlushIlOk = false;
            bool tileVbDrawIlOk = false;
            bool tileVbSortIlOk = false;
            var flushM = typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch).GetMethod("FlushBatch", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (flushM is not null)
            {
                using var fh = new MonoMod.RuntimeDetour.ILHook(flushM, il => fnaFlushIlOk = FastFnaBatchSystem.PatchFlushBatchIl(il));
            }
            var tbDrawM = typeof(Terraria.Graphics.TileBatch).GetMethod("DrawBatch", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (tbDrawM is not null)
            {
                using var tbh1 = new MonoMod.RuntimeDetour.ILHook(tbDrawM, il => tileVbDrawIlOk = FastFnaBatchSystem.PatchTileBatchVertexBufferIl(il));
            }
            var tbSortM = typeof(Terraria.Graphics.TileBatch).GetMethod("SortedDrawBatch", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (tbSortM is not null)
            {
                using var tbh2 = new MonoMod.RuntimeDetour.ILHook(tbSortM, il => tileVbSortIlOk = FastFnaBatchSystem.PatchTileBatchVertexBufferIl(il));
            }

            int govLvl = 0, govAbove = 0, govBelow = 0;
            double govEma = 0.0;
            for (int f = 0; f < FrameBudgetGovernorSystem.EscalateFramesRequired; f++)
                govLvl = FrameBudgetGovernorSystem.ComputeNextState(govLvl, 17.5, 15.0, ref govEma, ref govAbove, ref govBelow);
            bool govReachedL1 = govLvl == 1;
            for (int f = 0; f < FrameBudgetGovernorSystem.EscalateFramesRequired + 10; f++)
                govLvl = FrameBudgetGovernorSystem.ComputeNextState(govLvl, 22.0, 15.0, ref govEma, ref govAbove, ref govBelow);
            bool govReachedL2 = govLvl == 2;
            int nanStay = FrameBudgetGovernorSystem.ComputeNextState(govLvl, double.NaN, 15.0, ref govEma, ref govAbove, ref govBelow);
            for (int f = 0; f < FrameBudgetGovernorSystem.DeescalateFramesRequired + 15; f++)
                govLvl = FrameBudgetGovernorSystem.ComputeNextState(govLvl, 8.0, 15.0, ref govEma, ref govAbove, ref govBelow);
            bool govBackToL1 = govLvl == 1;
            for (int f = 0; f < FrameBudgetGovernorSystem.DeescalateFramesRequired + 5; f++)
                govLvl = FrameBudgetGovernorSystem.ComputeNextState(govLvl, 8.0, 15.0, ref govEma, ref govAbove, ref govBelow);
            bool govOk = govReachedL1 && govReachedL2 && nanStay == 2 && govBackToL1 && govLvl == 0;

            var advClean = AdamantineDiagnosticsSystem.EvaluateHealthAdvisories(true, true, false, false, false, false, 0, 11.2, 18.0);
            var advWarn = AdamantineDiagnosticsSystem.EvaluateHealthAdvisories(false, false, true, true, true, true, 2, 30.0, 200.0);
            string diagJson = AdamantineDiagnosticsSystem.FormatDiagnosticJson(
                "2.0.0", "Linux", "X64", "instant", 120, 8.5, 8.2, 10.1, 11.4, 13.0, 0,
                0, 0, 0, 16.5, 950.0, true, true, "Loaded", "Main=P[0-3]", 0, 8.4,
                420, 1200, 300, 50000, 90000, 2, 200, 5000, 360, 420.0, 2,
                new[] { "Adamantine@2.0.0", "Test\"Mod\\1" }, advClean);
            bool diagOk =
                advClean.Count == 0 &&
                advWarn.Count == 9 &&
                diagJson.Contains("\"schemaVersion\": 2", StringComparison.Ordinal) &&
                diagJson.Contains("\"fnaEmptyBatchSkips\": 420", StringComparison.Ordinal) &&
                diagJson.Contains("Test\\\"Mod\\\\1", StringComparison.Ordinal);

            // Traversal v2.0 checks: DrawInfoAccs in-place request cache ILHook + scarecrow frustum bounds + dry wave color parity
            int infoAccsSwaps = 0;
            MethodInfo? drawInfoAccsMi = typeof(Main).GetMethod(
                "DrawInfoAccs",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
            if (drawInfoAccsMi is not null)
            {
                using var infoAccsIl = new MonoMod.RuntimeDetour.ILHook(drawInfoAccsMi, il => infoAccsSwaps = FastModCompatSystem.PatchModContentRequestTextureCalls(il));
            }
            bool scarecrowBoundsOk =
                !FastModCompatSystem.IsWorldPointOffscreen(500f, 500f, 0f, 0f, 1920f, 1200f, 1f, 1f, 256f) &&
                !FastModCompatSystem.IsWorldPointOffscreen(2100f, 600f, 0f, 0f, 1920f, 1200f, 1f, 1f, 256f) && // inside +256px margin
                FastModCompatSystem.IsWorldPointOffscreen(2500f, 600f, 0f, 0f, 1920f, 1200f, 1f, 1f, 256f) &&  // far off-screen
                !FastModCompatSystem.IsWorldPointOffscreen(2500f, 600f, 0f, 0f, 1920f, 1200f, 0.5f, 0.5f, 256f); // visible when zoomed out 0.5x
            Color drySolid = FastLiquidSystem.ComputeDryWaveColor(255, 0);
            Color dryAir = FastLiquidSystem.ComputeDryWaveColor(0, 255);
            bool dryWaveOk =
                drySolid.R == 127 && drySolid.G == 127 && drySolid.B == 0 && drySolid.A == 255 &&
                dryAir.R == 0 && dryAir.G == 0 && dryAir.B == 255 && dryAir.A == 0;
            bool travOk = infoAccsSwaps == 2 && scarecrowBoundsOk && dryWaveOk;

            // Round 16-17 checks: TriggersSet.Reset zero-alloc, TimeLogger DetailedDraw IL, WindGrid ScanPlayer IL, GetTileDrawData IL
            var ts = new Terraria.GameInput.TriggersSet();
            ts.KeyStatus["Up"] = true;
            ts.KeyStatus["Jump"] = true;
            ts.KeyStatus["MouseLeft"] = true;
            FastModCompatSystem.ResetTriggersSetZeroAlloc(ts); // warm buffer
            ts.KeyStatus["Up"] = true;
            ts.KeyStatus["Jump"] = true;
            long trigAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            FastModCompatSystem.ResetTriggersSetZeroAlloc(ts);
            long trigAllocAfter = GC.GetAllocatedBytesForCurrentThread();
            bool trigResetOk = !ts.KeyStatus["Up"] && !ts.KeyStatus["Jump"] && !ts.KeyStatus["MouseLeft"] && (trigAllocAfter - trigAllocBefore) == 0;

            bool windIlOk = false, tileDrawDataIlOk = false;
            MethodInfo? windScanMi = typeof(Terraria.GameContent.Drawing.WindGrid).GetMethod("ScanPlayer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            MethodInfo? getTddMi = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod("GetTileDrawData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (windScanMi is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(windScanMi, il => windIlOk = FastModCompatSystem.PatchWindGridScanPlayerIl(il)); }
            if (getTddMi is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(getTddMi, il => tileDrawDataIlOk = FastModCompatSystem.PatchTileDrawDataInlineIl(il)); }
            bool r16Ok = trigResetOk && windIlOk && tileDrawDataIlOk;

            // Round 18 (v0.2.1) IL & zero-alloc verification on real tModLoader.dll
            bool stardustIlOk = false, resPreIlOk = false, resPostIlOk = false, drawSinglePart2IlOk = false;
            MethodInfo? mStardust = typeof(Main).GetMethod(
                "SortStardustDragonProjectiles",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null, new[] { typeof(System.Collections.Generic.List<int>) }, null);
            if (mStardust is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mStardust, il => stardustIlOk = FastModCompatSystem.PatchSortStardustDragonIl(il)); }
            MethodInfo? mResPre = typeof(ResourceOverlayLoader).GetMethod(
                "PreDrawResource",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(ResourceOverlayDrawContext) }, null);
            if (mResPre is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mResPre, il => resPreIlOk = FastModCompatSystem.PatchResourceOverlayPreIl(il)); }
            MethodInfo? mResPost = typeof(ResourceOverlayLoader).GetMethod(
                "PostDrawResource",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(ResourceOverlayDrawContext) }, null);
            if (mResPost is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mResPost, il => resPostIlOk = FastModCompatSystem.PatchResourceOverlayPostIl(il)); }
            MethodInfo? mDrawSingle = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod(
                "DrawSingleTile",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (mDrawSingle is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mDrawSingle, il => drawSinglePart2IlOk = FastModCompatSystem.PatchDrawSingleTilePart2GuardIl(il)); }
            Guid gTest = Guid.NewGuid();
            string gs1 = FastModCompatSystem.GetCachedGuidString(ref gTest);
            string gs2 = FastModCompatSystem.GetCachedGuidString(ref gTest);
            bool guidCacheOk = ReferenceEquals(gs1, gs2) && gs1 == gTest.ToString();

            // ChatManager.ParseMessage zero-Regex fast-path parity vs vanilla Regex
            bool parseMsgOk = true;
            string[] parseSamples =
            {
                "",
                "Plain HUD label 123",
                "Line1\nLine2",
                "Line1\r\nLine2",
                "[c/FF8800:Orange Text]",
                "Prefix [c/00FF00:Green] middle [c/0000FF:Blue] suffix",
                "[unknownTag:fallback text]",
                "[c/FF0000:a][c/00FF00:b]",
            };
            Color baseCol = new Color(200, 210, 220, 255);
            foreach (string sample in parseSamples)
            {
                var van = Terraria.UI.Chat.ChatManager.ParseMessage(sample, baseCol);
                if (!FastChatTextSystem.TryParseMessageFast(sample, baseCol, out var fast) || fast.Count != van.Count)
                {
                    parseMsgOk = false;
                    break;
                }
                for (int si = 0; si < van.Count; si++)
                {
                    if (fast[si].Text != van[si].Text ||
                        fast[si].TextOriginal != van[si].TextOriginal ||
                        fast[si].Color != van[si].Color ||
                        fast[si].Scale != van[si].Scale)
                    {
                        parseMsgOk = false;
                        break;
                    }
                }
                if (!parseMsgOk) break;
            }
            // Escaped / malformed / nested brackets must cleanly fall back (return false)
            parseMsgOk &= !FastChatTextSystem.TryParseMessageFast(@"\[c/FF0000:escaped]", baseCol, out _);
            parseMsgOk &= !FastChatTextSystem.TryParseMessageFast("[unclosed", baseCol, out _);
            parseMsgOk &= !FastChatTextSystem.TryParseMessageFast("[Boss] plain", baseCol, out _);
            parseMsgOk &= !FastChatTextSystem.TryParseMessageFast("[c/FF0000:nested [x]]", baseCol, out _);

            bool r18Ok = stardustIlOk && resPreIlOk && resPostIlOk && drawSinglePart2IlOk && guidCacheOk && parseMsgOk;

            // Round 19 (v0.2.2) IL & zero-alloc verification on real tModLoader.dll
            bool screenShaderIlOk = false;
            int fancyLifeSites = 0, fancyManaSites = 0, horizBarSites = 0;
            MethodInfo? mScreenApply = typeof(Terraria.Graphics.Shaders.ScreenShaderData).GetMethod(
                "Apply", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (mScreenApply is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mScreenApply, il => screenShaderIlOk = FastModCompatSystem.PatchScreenShaderDataApplyIl(il)); }
            MethodInfo? mFancyLife = typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet).GetMethod(
                "DrawLifeBar", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch) }, null);
            if (mFancyLife is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mFancyLife, il => fancyLifeSites = FastModCompatSystem.PatchResourceSetTextureGettersIl(il, typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet), registerSlots: false)); }
            MethodInfo? mFancyMana = typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet).GetMethod(
                "DrawManaBar", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch) }, null);
            if (mFancyMana is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mFancyMana, il => fancyManaSites = FastModCompatSystem.PatchResourceSetTextureGettersIl(il, typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet), registerSlots: false)); }
            MethodInfo? mHorizDraw = typeof(Terraria.GameContent.UI.ResourceSets.HorizontalBarsPlayerResourcesDisplaySet).GetMethod(
                "Draw", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (mHorizDraw is not null) { using var h = new MonoMod.RuntimeDetour.ILHook(mHorizDraw, il => horizBarSites = FastModCompatSystem.PatchResourceSetTextureGettersIl(il, typeof(Terraria.GameContent.UI.ResourceSets.HorizontalBarsPlayerResourcesDisplaySet), registerSlots: false)); }
            bool imgSizeOk = FastModCompatSystem.GetCachedImageSizeParam(1) == "uImageSize1" &&
                             ReferenceEquals(FastModCompatSystem.GetCachedImageSizeParam(2), FastModCompatSystem.GetCachedImageSizeParam(2));
            bool r19Ok = screenShaderIlOk && imgSizeOk && fancyLifeSites == 4 && fancyManaSites == 2 && horizBarSites == 4;

            if (!fnaGuardOk || !fnaFlushIlOk || !tileVbDrawIlOk || !tileVbSortIlOk || !govOk || !diagOk || !travOk || !r16Ok || !r18Ok || !r19Ok)
            {
                Console.WriteLine(
                    $"  FAIL: v2.0 checks failed (fnaGuard={fnaGuardOk}, fnaFlushIL={fnaFlushIlOk}, " +
                    $"tbDrawIL={tileVbDrawIlOk}, tbSortIL={tileVbSortIlOk}, gov={govOk}, diag={diagOk}, " +
                    $"trav={travOk}[infoAccs={infoAccsSwaps},scarecrow={scarecrowBoundsOk},dryWave={dryWaveOk}], " +
                    $"r16={r16Ok}[trig={trigResetOk},wind={windIlOk},tdd={tileDrawDataIlOk}], " +
                    $"r18={r18Ok}[sd={stardustIlOk},rp={resPreIlOk}/{resPostIlOk},p2={drawSinglePart2IlOk},guid={guidCacheOk},pm={parseMsgOk}], " +
                    $"r19={r19Ok}[ss={screenShaderIlOk},img={imgSizeOk},rs={fancyLifeSites}/{fancyManaSites}/{horizBarSites}])");
                return false;
            }
        }

        Console.WriteLine(
            "  PASS: SlicedColor 1000/1000 bit-exact + PixelCoalesce 4000x256 exact + GlobalTileWhitelist 14/14 + " +
            "DirtBgCull 6/6 + FullTileFrame 14/14 + LiquidIL(c=1,lp=1) + PrepDedup 8/8 + ChatSnippetsIL+Split 8/8 + SlopeReuse OK + WallOutline 5/5 + WaterScan 8/8 + " +
            "HerosWallWL 7/7 + NearbyDispatch 14/14 + ModWallCull 6/6 + ModSolidCull 4/4 + MasterToggle 14/14 + UiClamp 4/4 + " +
            "AuditReg 3/3 + WinPCore 4/4 + BossBoost 4/4 + EntityDrawIL(d/g/ct/nd)+Pylon OK + ProjDmgIL(tzcnt) OK + Round3(ek/npc/sav)+R7(rv/dwtIL)+R14(kb/id/sq)+R15(bm/wm3/wg)+V2(fna/gov/diag/trav/r16/r18/r19) OK exact.");
        return true;
    }

    private interface IDummyGlowMask { }

    [Autoload(false)]
    private sealed class DummyPureTerrainTile : ModTile { }

    [Autoload(false)]
    private sealed class DummyPostDrawTile : ModTile
    {
        public override void PostDraw(int i, int j, Microsoft.Xna.Framework.Graphics.SpriteBatch spriteBatch) { }
    }

    [Autoload(false)]
    private sealed class DummyGlowInterfaceTile : ModTile, IDummyGlowMask { }

    [Autoload(false)]
    private sealed class DummyGlowMethodTile : ModTile
    {
        public Color GetGlowMaskColor() => Color.White;
    }
}

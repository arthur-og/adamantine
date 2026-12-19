#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Terraria.Graphics.Light;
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

        Console.WriteLine("============================================================");
        Console.WriteLine(failures == 0
            ? "  RESULT: ALL 4 HEADLESS SUITES PASSED"
            : $"  RESULT: {failures} SUITE(S) FAILED");
        Console.WriteLine("============================================================");
        return failures == 0 ? 0 : 1;
    }

    private static bool TestAbiAndReloadLifecycle()
    {
        Console.WriteLine("[1/4] ABI Handshake & 10x Reload Lifecycle");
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
        Console.WriteLine("[2/4] Real Terraria.Graphics.Light.LightMap.Blur Parity & Benchmark");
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
            Vector3* decays = stackalloc Vector3[5];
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
        Console.WriteLine("[3/4] Spatial Hash Bitset Parity & Benchmark (200 NPCs x 500 Projectiles)");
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

            Span<ulong> words = stackalloc ulong[4] { w0, w1, w2, w3 };
            var bitsetHits = new HashSet<int>();
            for (int wi = 0; wi < 4; wi++)
            {
                ulong bits = words[wi];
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

                    Span<ulong> words = stackalloc ulong[4] { w0, w1, w2, w3 };
                    for (int wi = 0; wi < 4; wi++)
                    {
                        ulong bits = words[wi];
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
        Console.WriteLine("[4/4] Dust Batch Culling Parity & Benchmark (6000 Particles)");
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
}

#nullable enable
using System;
using System.Diagnostics;
using System.Runtime;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Automated client-side frametime benchmark (OpenGL vs Vulkan) triggered ONLY when
/// ADAMANTINE_BENCH_CLIENT=1 is set. Measures real Main.DoDraw frametimes, P95/P99,
/// spikes (with GC Gen0/1/2 attribution), and RSS memory after steady-state warmup.
/// </summary>
public sealed class ClientGpuBenchSystem : ModSystem
{
    private const int WarmupFrames = 180;
    private const int MeasureFrames = 300;

    private static bool _active;
    private static int _frameCount;
    private static long _lastTick;
    private static double[]? _samplesMs;
    private static int _gc0Start, _gc1Start, _gc2Start;
    private static int _gc0Prev, _gc1Prev, _gc2Prev;
    private static int _spikeCount;

    public override void Load()
    {
        if (Main.dedServ || Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_CLIENT") != "1")
            return;

        _active = true;
        _frameCount = 0;
        _lastTick = 0;
        _spikeCount = 0;
        _samplesMs = new double[MeasureFrames];
        On_Main.DoDraw += OnDoDraw;
    }

    public override void Unload()
    {
        if (_active)
        {
            On_Main.DoDraw -= OnDoDraw;
            _active = false;
        }
        _samplesMs = null;
    }

    private static void OnDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
    {
        long now = Stopwatch.GetTimestamp();
        orig(self, gameTime);

        if (!_active || _samplesMs is null)
            return;

        if (_lastTick != 0)
        {
            double dtMs = (now - _lastTick) * 1000.0 / Stopwatch.Frequency;
            if (_frameCount == WarmupFrames)
            {
                _gc0Start = _gc0Prev = GC.CollectionCount(0);
                _gc1Start = _gc1Prev = GC.CollectionCount(1);
                _gc2Start = _gc2Prev = GC.CollectionCount(2);
            }

            if (_frameCount >= WarmupFrames)
            {
                int idx = _frameCount - WarmupFrames;
                int g0 = GC.CollectionCount(0);
                int g1 = GC.CollectionCount(1);
                int g2 = GC.CollectionCount(2);

                if (dtMs > 25.0 && _spikeCount < 10)
                {
                    _spikeCount++;
                    Console.WriteLine(
                        $"  [SPIKE] frame={idx} dt={dtMs:F2}ms dGC=({g0 - _gc0Prev},{g1 - _gc1Prev},{g2 - _gc2Prev})");
                }
                _gc0Prev = g0;
                _gc1Prev = g1;
                _gc2Prev = g2;

                if (idx < MeasureFrames)
                {
                    _samplesMs[idx] = dtMs;
                }
                if (idx + 1 >= MeasureFrames)
                {
                    FinishAndExit();
                    return;
                }
            }
            _frameCount++;
        }
        _lastTick = now;
    }

    private static void FinishAndExit()
    {
        _active = false;
        double[] samples = _samplesMs!;
        Array.Sort(samples);

        double sum = 0.0;
        for (int i = 0; i < samples.Length; i++)
            sum += samples[i];

        double avg = sum / samples.Length;
        double p50 = samples[samples.Length / 2];
        double p95 = samples[(int)(samples.Length * 0.95)];
        double p99 = samples[(int)(samples.Length * 0.99)];
        double max = samples[^1];
        double avgFps = avg > 0.0 ? 1000.0 / avg : 0.0;
        long rssMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);

        int d0 = GC.CollectionCount(0) - _gc0Start;
        int d1 = GC.CollectionCount(1) - _gc1Start;
        int d2 = GC.CollectionCount(2) - _gc2Start;

        string driver = Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER") ?? "Default";
        string mailbox = Environment.GetEnvironmentVariable("FNA3D_VULKAN_FORCE_MAILBOX_VSYNC") ?? "0";
        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine($"  ADAMANTINE CLIENT BENCHMARK ({driver}, mailbox={mailbox}, GC={GCSettings.LatencyMode})");
        Console.WriteLine($"  Frames: {samples.Length} (after {WarmupFrames} warmup)");
        Console.WriteLine($"  Avg: {avg:F3} ms ({avgFps:F2} FPS) | P50: {p50:F3} ms | P95: {p95:F3} ms | P99: {p99:F3} ms | Max: {max:F3} ms");
        Console.WriteLine($"  GC delta during 300f: Gen0={d0}, Gen1={d1}, Gen2={d2} | Spikes(>25ms)={_spikeCount}");
        Console.WriteLine($"  Memory RSS: {rssMb} MB | Bridge: {NativeBridge.LastStatus}");
        Console.WriteLine("============================================================");

        EngineHost.Shutdown();
        NativeBridge.Shutdown();
        Environment.Exit(0);
    }
}

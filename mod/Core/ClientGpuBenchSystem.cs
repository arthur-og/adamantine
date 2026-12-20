#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Frametime benchmark supporting BOTH:
/// 1. Automated CLI mode (ADAMANTINE_BENCH_CLIENT=1, menu-only, exits after 300 frames)
/// 2. Live in-world mode (/adamantine bench [frames], measures real gameplay with Lights/Calamity/water)
/// Appends every completed run to &lt;SavePath&gt;/adamantine-bench.csv for apples-to-apples OpenGL vs Vulkan comparisons.
/// </summary>
public sealed class ClientGpuBenchSystem : ModSystem
{
    private const int CliWarmupFrames = 180;
    private const int CliMeasureFrames = 300;
    private const int LiveWarmupFrames = 60;

    private static bool _hooked;
    private static bool _active;
    private static bool _exitOnFinish;
    private static int _warmupFrames;
    private static int _measureFrames;
    private static int _frameCount;
    private static long _lastTick;
    private static double[]? _samplesMs;
    private static int _gc0Start, _gc1Start, _gc2Start;
    private static int _gc0Prev, _gc1Prev, _gc2Prev;
    private static int _spikeCount;
    private static string _lastSummary = "No benchmark run yet";

    internal static bool IsRunning => _active;
    internal static string LastSummary => _lastSummary;
    internal static string CsvPath => Path.Combine(Main.SavePath, "adamantine-bench.csv");

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _active = false;
        _hooked = false;

        if (Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_CLIENT") == "1")
        {
            StartRun(CliWarmupFrames, CliMeasureFrames, exitOnFinish: true);
        }
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ || !_active || _exitOnFinish)
            return;

        _active = false;
        _samplesMs = null;
        if (_hooked)
        {
            Main.QueueMainThreadAction(static () =>
            {
                if (_hooked && !_active)
                {
                    On_Main.DoDraw -= OnDoDraw;
                    _hooked = false;
                }
            });
        }
    }

    public override void Unload()
    {
        if (_hooked)
        {
            On_Main.DoDraw -= OnDoDraw;
            _hooked = false;
        }
        _active = false;
        _samplesMs = null;
    }

    internal static bool StartLiveBenchmark(int frames)
    {
        if (Main.dedServ || _active)
            return false;

        int clamped = Math.Clamp(frames, 60, 1800);
        StartRun(LiveWarmupFrames, clamped, exitOnFinish: false);
        return true;
    }

    private static void StartRun(int warmupFrames, int measureFrames, bool exitOnFinish)
    {
        _warmupFrames = warmupFrames;
        _measureFrames = measureFrames;
        _exitOnFinish = exitOnFinish;
        _frameCount = 0;
        _lastTick = 0;
        _spikeCount = 0;
        _samplesMs = new double[measureFrames];
        _active = true;

        if (!_hooked)
        {
            On_Main.DoDraw += OnDoDraw;
            _hooked = true;
        }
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
            if (_frameCount == _warmupFrames)
            {
                _gc0Start = _gc0Prev = GC.CollectionCount(0);
                _gc1Start = _gc1Prev = GC.CollectionCount(1);
                _gc2Start = _gc2Prev = GC.CollectionCount(2);
            }

            if (_frameCount >= _warmupFrames)
            {
                int idx = _frameCount - _warmupFrames;
                int g0 = GC.CollectionCount(0);
                int g1 = GC.CollectionCount(1);
                int g2 = GC.CollectionCount(2);

                if (dtMs > 25.0)
                {
                    _spikeCount++;
                    if (_exitOnFinish && _spikeCount <= 10)
                    {
                        Console.WriteLine(
                            $"  [SPIKE] frame={idx} dt={dtMs:F2}ms dGC=({g0 - _gc0Prev},{g1 - _gc1Prev},{g2 - _gc2Prev})");
                    }
                }
                _gc0Prev = g0;
                _gc1Prev = g1;
                _gc2Prev = g2;

                if (idx < _measureFrames)
                {
                    _samplesMs[idx] = dtMs;
                }
                if (idx + 1 >= _measureFrames)
                {
                    FinishRun();
                    return;
                }
            }
            _frameCount++;
        }
        _lastTick = now;
    }

    private static void FinishRun()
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
        var (rssMb, swapMb) = ReadProcessMemoryMb();

        int d0 = GC.CollectionCount(0) - _gc0Start;
        int d1 = GC.CollectionCount(1) - _gc1Start;
        int d2 = GC.CollectionCount(2) - _gc2Start;

        string driver = Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER") ?? "OpenGL";
        string mailbox = Environment.GetEnvironmentVariable("FNA3D_VULKAN_FORCE_MAILBOX_VSYNC") ?? "0";
        string glThread = Environment.GetEnvironmentVariable("mesa_glthread") ?? "false";
        string gcConserve = Environment.GetEnvironmentVariable("DOTNET_GCConserveMemory") ?? "0";
        string scene = Main.gameMenu ? "MENU" : "IN_WORLD";
        bool lightsLoaded = ModLoader.HasMod("Lights");
        string res = $"{Main.screenWidth}x{Main.screenHeight}";

        _lastSummary =
            $"{driver} ({scene}, {res}, Lights={lightsLoaded}): avg={avg:F2}ms ({avgFps:F1} FPS) " +
            $"P50={p50:F2} P95={p95:F2} P99={p99:F2} max={max:F2}ms | spikes={_spikeCount} " +
            $"GC=({d0},{d1},{d2}) RSS={rssMb}MB Swap={swapMb}MB";

        string report =
            $"\n============================================================\n" +
            $"  ADAMANTINE CLIENT BENCHMARK ({driver}, mailbox={mailbox}, glthread={glThread}, GCConserve={gcConserve}, GC={GCSettings.LatencyMode})\n" +
            $"  Scene: {scene} | Res: {res} | Lights: {lightsLoaded} | Frames: {samples.Length} (warmup {_warmupFrames})\n" +
            $"  Avg: {avg:F3} ms ({avgFps:F2} FPS) | P50: {p50:F3} ms | P95: {p95:F3} ms | P99: {p99:F3} ms | Max: {max:F3} ms\n" +
            $"  GC delta: Gen0={d0}, Gen1={d1}, Gen2={d2} | Spikes(>25ms)={_spikeCount}\n" +
            $"  Memory: RSS={rssMb} MB, Swap={swapMb} MB | Bridge: {NativeBridge.LastStatus}\n" +
            $"============================================================";

        Console.WriteLine(report);
        Adamantine.Instance?.Logger.Info(report);
        AppendCsv(driver, mailbox, glThread, gcConserve, scene, res, lightsLoaded, samples.Length, avg, avgFps, p50, p95, p99, max, _spikeCount, d0, d1, d2, rssMb, swapMb);

        if (!_exitOnFinish)
        {
            if (_hooked)
            {
                Main.QueueMainThreadAction(static () =>
                {
                    if (_hooked && !_active)
                    {
                        On_Main.DoDraw -= OnDoDraw;
                        _hooked = false;
                    }
                });
            }
            if (!Main.gameMenu)
            {
                Main.NewText($"[Adamantine Bench] {_lastSummary}", Color.LightGreen);
                Main.NewText($"[Adamantine Bench] Saved -> {CsvPath}", Color.LightGray);
            }
            return;
        }

        EngineHost.Shutdown();
        NativeBridge.Shutdown();
        Environment.Exit(0);
    }

    private static void AppendCsv(
        string driver, string mailbox, string glThread, string gcConserve,
        string scene, string res, bool lightsLoaded, int frames,
        double avg, double fps, double p50, double p95, double p99, double max,
        int spikes, int g0, int g1, int g2, long rssMb, long swapMb)
    {
        try
        {
            string path = CsvPath;
            bool writeHeader = !File.Exists(path);
            using var sw = new StreamWriter(path, append: true);
            if (writeHeader)
            {
                sw.WriteLine("timestamp,driver,mailbox,glthread,gc_conserve,scene,res,lights,frames,avg_ms,avg_fps,p50_ms,p95_ms,p99_ms,max_ms,spikes_25ms,gc0,gc1,gc2,rss_mb,swap_mb");
            }
            sw.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:O},{1},{2},{3},{4},{5},{6},{7},{8},{9:F3},{10:F2},{11:F3},{12:F3},{13:F3},{14:F3},{15},{16},{17},{18},{19},{20}",
                DateTime.Now, driver, mailbox, glThread, gcConserve, scene, res, lightsLoaded, frames,
                avg, fps, p50, p95, p99, max, spikes, g0, g1, g2, rssMb, swapMb));
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Warn($"[Adamantine] Could not append bench CSV: {ex.Message}");
        }
    }

    private static (long RssMb, long SwapMb) ReadProcessMemoryMb()
    {
        long rssMb;
        using (var proc = Process.GetCurrentProcess())
        {
            rssMb = proc.WorkingSet64 / (1024 * 1024);
        }
        long swapMb = 0;

        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string line in File.ReadLines("/proc/self/status"))
                {
                    if (line.StartsWith("VmSwap:", StringComparison.Ordinal))
                    {
                        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                            swapMb = kb / 1024;
                        break;
                    }
                }
            }
            catch
            {
                // Ignore read failure
            }
        }

        return (rssMb, swapMb);
    }
}

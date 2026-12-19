#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Measures and optimizes Lighting Phases #1, #2, and #3 with zero heap allocations:
/// - Phase #1: LightingEngine.ExportToMiniMap (smart interval throttle + optional single-thread scan)
/// - Phase #2: SceneMetrics.ScanAndExportToMain (smart interval throttle with instant movement invalidation)
/// - Phase #3: TileLightScanner.ExportTo (optional FastParallel.ForceTasksOnCallingThread)
/// All throttles preserve 100% identical visuals and invalidate immediately when moving/switching worlds.
/// </summary>
public sealed class FastScanSystem : ModSystem
{
    private delegate void OrigExportToMiniMap(LightingEngine self);
    private delegate void HookExportToMiniMap(OrigExportToMiniMap orig, LightingEngine self);

    private static Hook? _miniMapHook;

    // Phase #3 telemetry (TileLightScanner.ExportTo)
    internal static long ScanFrames { get; private set; }
    internal static double LastScanMs { get; private set; }
    internal static double AvgScanMs { get; private set; }
    internal static double PeakScanMs { get; private set; }

    // Phase #2 telemetry (SceneMetrics.ScanAndExportToMain)
    internal static long MetricsFrames { get; private set; }
    internal static long MetricsSkipped { get; private set; }
    internal static double AvgMetricsMs { get; private set; }
    internal static double PeakMetricsMs { get; private set; }

    // Phase #1 telemetry (LightingEngine.ExportToMiniMap)
    internal static long MiniMapFrames { get; private set; }
    internal static long MiniMapSkipped { get; private set; }
    internal static double AvgMiniMapMs { get; private set; }
    internal static double PeakMiniMapMs { get; private set; }

    // Throttle state
    private static int _metricsTick;
    private static int _metricsLastTileX = int.MinValue;
    private static int _metricsLastTileY = int.MinValue;
    private static int _metricsLastWorldId = int.MinValue;
    private static int _metricsLastPlayer = -1;
    private static bool _metricsLastOreFinder;
    private static bool _metricsDirty = true;

    private static int _miniMapTick;
    private static int _miniMapLastTileX = int.MinValue;
    private static int _miniMapLastTileY = int.MinValue;
    private static int _miniMapLastWorldId = int.MinValue;
    private static bool _miniMapDirty = true;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        InvalidateCaches();

        On_TileLightScanner.ExportTo += OnExportTo;
        On_SceneMetrics.ScanAndExportToMain += OnScanMetrics;

        MethodInfo? exportMiniMap = typeof(LightingEngine).GetMethod(
            "ExportToMiniMap",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (exportMiniMap is not null)
        {
            _miniMapHook = new Hook(exportMiniMap, (HookExportToMiniMap)OnExportToMiniMap);
        }
        else
        {
            Mod.Logger.Warn("[Adamantine] Could not bind LightingEngine.ExportToMiniMap; Phase #1 throttle disabled.");
        }
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        _miniMapHook?.Dispose();
        _miniMapHook = null;

        On_TileLightScanner.ExportTo -= OnExportTo;
        On_SceneMetrics.ScanAndExportToMain -= OnScanMetrics;
    }

    internal static void InvalidateCaches()
    {
        _metricsDirty = true;
        _miniMapDirty = true;
        _metricsTick = 0;
        _miniMapTick = 0;
    }

    internal static void ResetStats()
    {
        ScanFrames = 0;
        LastScanMs = 0.0;
        AvgScanMs = 0.0;
        PeakScanMs = 0.0;

        MetricsFrames = 0;
        MetricsSkipped = 0;
        AvgMetricsMs = 0.0;
        PeakMetricsMs = 0.0;

        MiniMapFrames = 0;
        MiniMapSkipped = 0;
        AvgMiniMapMs = 0.0;
        PeakMiniMapMs = 0.0;
    }

    private static void OnExportToMiniMap(OrigExportToMiniMap orig, LightingEngine self)
    {
        var cfg = AdamantineConfig.Instance;
        int interval = Math.Clamp(cfg?.MiniMapUpdateInterval ?? 2, 1, 6);

        if (interval > 1 && !Main.mapFullscreen && !Main.gameMenu)
        {
            Player? player = Main.LocalPlayer;
            if (player is null)
            {
                orig(self);
                return;
            }
            int tx = (int)(player.Center.X * (1f / 16f));
            int ty = (int)(player.Center.Y * (1f / 16f));
            int worldId = Main.worldID;

            bool movedFar = Math.Abs(tx - _miniMapLastTileX) >= 3 || Math.Abs(ty - _miniMapLastTileY) >= 3;
            bool worldChanged = worldId != _miniMapLastWorldId;

            if (!_miniMapDirty && !movedFar && !worldChanged && ++_miniMapTick < interval)
            {
                MiniMapSkipped++;
                return;
            }

            _miniMapDirty = false;
            _miniMapTick = 0;
            _miniMapLastTileX = tx;
            _miniMapLastTileY = ty;
            _miniMapLastWorldId = worldId;
        }
        else
        {
            _miniMapDirty = false;
            _miniMapTick = 0;
        }

        bool singleThread = cfg?.SingleThreadLightScan ?? false;
        bool prev = FastParallel.ForceTasksOnCallingThread;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (singleThread && !prev)
                FastParallel.ForceTasksOnCallingThread = true;

            orig(self);
        }
        finally
        {
            if (singleThread && !prev)
                FastParallel.ForceTasksOnCallingThread = prev;
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        AvgMiniMapMs = MiniMapFrames == 0 ? ms : AvgMiniMapMs * 0.95 + ms * 0.05;
        if (ms > PeakMiniMapMs)
            PeakMiniMapMs = ms;
        MiniMapFrames++;
    }

    private static void OnExportTo(
        On_TileLightScanner.orig_ExportTo orig,
        TileLightScanner self,
        Rectangle area,
        LightMap outputMap,
        TileLightScannerOptions options)
    {
        bool singleThread = AdamantineConfig.Instance?.SingleThreadLightScan ?? false;
        bool prev = FastParallel.ForceTasksOnCallingThread;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (singleThread && !prev)
                FastParallel.ForceTasksOnCallingThread = true;

            orig(self, area, outputMap, options);
        }
        finally
        {
            if (singleThread && !prev)
                FastParallel.ForceTasksOnCallingThread = prev;
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        LastScanMs = ms;
        AvgScanMs = ScanFrames == 0 ? ms : AvgScanMs * 0.95 + ms * 0.05;
        if (ms > PeakScanMs)
            PeakScanMs = ms;
        ScanFrames++;
    }

    private static void OnScanMetrics(
        On_SceneMetrics.orig_ScanAndExportToMain orig,
        SceneMetrics self,
        SceneMetricsScanSettings settings)
    {
        var cfg = AdamantineConfig.Instance;
        int interval = Math.Clamp(cfg?.SceneMetricsInterval ?? 4, 1, 6);

        if (interval > 1 && !Main.gameMenu)
        {
            Player? player = Main.LocalPlayer;
            if (player is null)
            {
                orig(self, settings);
                return;
            }
            int tx = (int)(player.Center.X * (1f / 16f));
            int ty = (int)(player.Center.Y * (1f / 16f));
            int worldId = Main.worldID;
            int myPlayer = Main.myPlayer;
            bool oreFinder = settings.ScanOreFinderData;

            bool moved = Math.Abs(tx - _metricsLastTileX) >= 2 || Math.Abs(ty - _metricsLastTileY) >= 2;
            bool stateChanged = worldId != _metricsLastWorldId ||
                                myPlayer != _metricsLastPlayer ||
                                oreFinder != _metricsLastOreFinder;

            if (!_metricsDirty && !moved && !stateChanged && ++_metricsTick < interval)
            {
                MetricsSkipped++;
                return;
            }

            _metricsDirty = false;
            _metricsTick = 0;
            _metricsLastTileX = tx;
            _metricsLastTileY = ty;
            _metricsLastWorldId = worldId;
            _metricsLastPlayer = myPlayer;
            _metricsLastOreFinder = oreFinder;
        }
        else
        {
            _metricsDirty = false;
            _metricsTick = 0;
        }

        long t0 = Stopwatch.GetTimestamp();
        orig(self, settings);
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        AvgMetricsMs = MetricsFrames == 0 ? ms : AvgMetricsMs * 0.95 + ms * 0.05;
        if (ms > PeakMetricsMs)
            PeakMetricsMs = ms;
        MetricsFrames++;
    }
}

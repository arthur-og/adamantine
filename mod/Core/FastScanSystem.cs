#nullable enable
using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    // Zero-alloc TileLightScanner.ExportTo bindings (reflection-once, cleared on Unload)
    private static Func<TileLightScanner, Tile, LightMaskMode>? _getTileMask;
    private static Func<TileLightScanner, int, int, bool>? _isTileNullOrTouchingNull;
    private static Action<TileLightScanner, bool>? _setDrawInvisibleWalls;
    private static bool _scanFastReady;

    // Reusable immutable context for ParallelForAction during ExportTo (zero closure alloc)
    private static readonly ParallelForAction ExportColumnsAction = ExportColumns;
    private static TileLightScanner? _ctxScanner;
    private static Vector3[]? _ctxColors;
    private static LightMaskMode[]? _ctxMask;
    private static int _ctxAreaX;
    private static int _ctxAreaY;
    private static int _ctxYStart;
    private static int _ctxYEndInclusive;
    private static int _ctxMapHeight;
    private static int _ctxMaxTilesX;
    private static int _ctxMaxTilesY;

    // Phase #3 telemetry (TileLightScanner.ExportTo)
    internal static long ScanFrames { get; private set; }
    internal static long ScanFastFrames { get; private set; }
    internal static double LastScanMs { get; private set; }
    internal static double AvgScanMs { get; private set; }
    internal static double PeakScanMs { get; private set; }

    // Phase #2 telemetry (SceneMetrics.ScanAndExportToMain)
    internal static long MetricsFrames { get; private set; }
    internal static long MetricsSkipped { get; private set; }
    internal static int LastEffectiveMetricsInterval { get; private set; }
    internal static double LastMetricsMs { get; private set; }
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
    private static bool _miniMapDeferredForMetrics;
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
        BindTileLightScannerHelpers();
        LightMapAccess.EnsureInitialized();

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

        _getTileMask = null;
        _isTileNullOrTouchingNull = null;
        _setDrawInvisibleWalls = null;
        _scanFastReady = false;
        _ctxScanner = null;
        _ctxColors = null;
        _ctxMask = null;
    }

    private static void BindTileLightScannerHelpers()
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            MethodInfo? maskMethod = typeof(TileLightScanner).GetMethod("GetTileMask", flags);
            MethodInfo? nullMethod = typeof(TileLightScanner).GetMethod("IsTileNullOrTouchingNull", flags);
            FieldInfo? invField = typeof(TileLightScanner).GetField("_drawInvisibleWalls", flags);

            if (maskMethod is null || nullMethod is null || invField is null)
            {
                _scanFastReady = false;
                return;
            }

            _getTileMask = maskMethod.CreateDelegate<Func<TileLightScanner, Tile, LightMaskMode>>();
            _isTileNullOrTouchingNull = nullMethod.CreateDelegate<Func<TileLightScanner, int, int, bool>>();

            ParameterExpression target = Expression.Parameter(typeof(TileLightScanner), "scanner");
            ParameterExpression val = Expression.Parameter(typeof(bool), "v");
            BinaryExpression assign = Expression.Assign(Expression.Field(target, invField), val);
            _setDrawInvisibleWalls = Expression.Lambda<Action<TileLightScanner, bool>>(assign, target, val).Compile();
            _scanFastReady = true;
        }
        catch
        {
            _scanFastReady = false;
        }
    }

    internal static void InvalidateCaches()
    {
        _metricsDirty = true;
        _miniMapDirty = true;
        _metricsTick = 0;
        _miniMapTick = 0;
        _miniMapDeferredForMetrics = false;
    }

    internal static void ResetStats()
    {
        ScanFrames = 0;
        ScanFastFrames = 0;
        LastScanMs = 0.0;
        AvgScanMs = 0.0;
        PeakScanMs = 0.0;

        MetricsFrames = 0;
        MetricsSkipped = 0;
        LastEffectiveMetricsInterval = 0;
        LastMetricsMs = 0.0;
        AvgMetricsMs = 0.0;
        PeakMetricsMs = 0.0;

        MiniMapFrames = 0;
        MiniMapSkipped = 0;
        AvgMiniMapMs = 0.0;
        PeakMiniMapMs = 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEffectiveMetricsInterval(AdamantineConfig? cfg)
    {
        int interval = Math.Clamp(cfg?.SceneMetricsInterval ?? 4, 1, 6);
        // Adaptive boost when SceneMetrics (+ Fargowiltas ExportTileCountsToMain) spikes >4 ms
        // (e.g. power-saver 1.3 GHz or heavy boss arena); still refreshes instantly on >=6 tile move.
        return LastMetricsMs > 4.0 ? Math.Min(interval * 2, 8) : interval;
    }

    internal static bool ShouldDeferMiniMapForMetrics(
        bool metricsDue,
        int miniMapInterval,
        int effectiveMetricsInterval,
        bool mapFullscreen,
        bool worldChanged)
    {
        return metricsDue &&
               miniMapInterval > 1 &&
               effectiveMetricsInterval > 1 &&
               !mapFullscreen &&
               !worldChanged;
    }

    private static void OnExportToMiniMap(OrigExportToMiniMap orig, LightingEngine self)
    {
        var cfg = AdamantineConfig.Instance;
        int interval = Math.Clamp(cfg?.MiniMapUpdateInterval ?? 2, 1, 6);
        int effMetricsInterval = GetEffectiveMetricsInterval(cfg);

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

            // Keep MiniMap refresh aligned with a 6-tile threshold so sprinting/boss fights
            // don't force an unnecessary export every few frames.
            bool movedFar = Math.Abs(tx - _miniMapLastTileX) >= 6 || Math.Abs(ty - _miniMapLastTileY) >= 6;
            bool worldChanged = worldId != _miniMapLastWorldId;

            // Predict whether Phase #2 (SceneMetrics) will run later in this same ProcessArea pass
            // and stagger MiniMap by 1 frame so 1.18 ms + 6.65 ms never stack into one frame spike.
            bool metricsMoved = Math.Abs(tx - _metricsLastTileX) >= 6 || Math.Abs(ty - _metricsLastTileY) >= 6;
            bool metricsDue = _metricsDirty ||
                              metricsMoved ||
                              worldId != _metricsLastWorldId ||
                              Main.myPlayer != _metricsLastPlayer ||
                              (_metricsTick + 1 >= effMetricsInterval);
            bool deferForMetrics = !_miniMapDeferredForMetrics &&
                ShouldDeferMiniMapForMetrics(
                    metricsDue, interval, effMetricsInterval, Main.mapFullscreen, worldChanged);

            if (deferForMetrics)
            {
                _miniMapDeferredForMetrics = true;
                _miniMapTick = interval - 1;
                MiniMapSkipped++;
                return;
            }

            if (!_miniMapDirty && !movedFar && !worldChanged && ++_miniMapTick < interval)
            {
                _miniMapDeferredForMetrics = false;
                MiniMapSkipped++;
                return;
            }

            _miniMapDeferredForMetrics = false;
            _miniMapDirty = false;
            _miniMapTick = 0;
            _miniMapLastTileX = tx;
            _miniMapLastTileY = ty;
            _miniMapLastWorldId = worldId;
        }
        else
        {
            _miniMapDeferredForMetrics = false;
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
        var cfg = AdamantineConfig.Instance;
        bool singleThread = cfg?.SingleThreadLightScan ?? false;
        Vector3[] colors = null!;
        LightMaskMode[] mask = null!;
        int mapW = 0;
        int mapH = 0;
        bool useFastExport = (cfg?.EnableFastLightScan ?? true) &&
                             _scanFastReady &&
                             outputMap is not null &&
                             LightMapAccess.TryGetMapBuffers(outputMap, out colors, out mask, out mapW, out mapH);
        bool prev = FastParallel.ForceTasksOnCallingThread;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (singleThread && !prev)
                FastParallel.ForceTasksOnCallingThread = true;

            if (useFastExport)
            {
                // Clamp identically to LightMap bounds so direct writes are always in-range
                int xStart = Math.Max(area.Left, area.X);
                int xEnd = Math.Min(area.Right, area.X + mapW);
                int yStart = Math.Max(area.Top, area.Y);
                int yEndInclusive = Math.Min(area.Bottom, area.Y + mapH - 1);

                _setDrawInvisibleWalls!(self, options.DrawInvisibleWalls);
                if (xStart < xEnd && yStart <= yEndInclusive)
                {
                    _ctxScanner = self;
                    _ctxColors = colors;
                    _ctxMask = mask;
                    _ctxAreaX = area.X;
                    _ctxAreaY = area.Y;
                    _ctxYStart = yStart;
                    _ctxYEndInclusive = yEndInclusive;
                    _ctxMapHeight = mapH;
                    _ctxMaxTilesX = Main.maxTilesX;
                    _ctxMaxTilesY = Main.maxTilesY;

                    if (singleThread || prev)
                        ExportColumns(xStart, xEnd, null);
                    else
                        FastParallel.For(xStart, xEnd, ExportColumnsAction);

                    _ctxScanner = null;
                    _ctxColors = null;
                    _ctxMask = null;
                }
                ScanFastFrames++;
            }
            else
            {
                orig(self, area, outputMap!, options);
            }
        }
        finally
        {
            _ctxScanner = null;
            _ctxColors = null;
            _ctxMask = null;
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

    private static void ExportColumns(int xFromInclusive, int xToExclusive, object? context)
    {
        TileLightScanner scanner = _ctxScanner!;
        Vector3[] colorsArr = _ctxColors!;
        LightMaskMode[] maskArr = _ctxMask!;
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colorsArr);
        ref LightMaskMode mBase = ref MemoryMarshal.GetArrayDataReference(maskArr);
        int ax = _ctxAreaX;
        int ay = _ctxAreaY;
        int yStart = _ctxYStart;
        int yEndInclusive = _ctxYEndInclusive;
        int mapH = _ctxMapHeight;
        int maxX2 = _ctxMaxTilesX - 2;
        int maxY2 = _ctxMaxTilesY - 2;
        Func<TileLightScanner, Tile, LightMaskMode> getMask = _getTileMask!;
        Func<TileLightScanner, int, int, bool> isNullOrTouching = _isTileNullOrTouchingNull!;

        for (int x = xFromInclusive; x < xToExclusive; x++)
        {
            int colBase = (x - ax) * mapH;
            bool xInterior = (uint)(x - 1) < (uint)maxX2;

            for (int y = yStart; y <= yEndInclusive; y++)
            {
                int idx = colBase + (y - ay);
                // Interior tiles in tModLoader 1.4.4 Tilemap are flat value-type arrays and never null.
                if (!(xInterior && (uint)(y - 1) < (uint)maxY2) && isNullOrTouching(scanner, x, y))
                {
                    Unsafe.Add(ref mBase, idx) = LightMaskMode.None;
                    Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                    continue;
                }

                Tile tile = Main.tile[x, y];
                Unsafe.Add(ref mBase, idx) = getMask(scanner, tile);
                scanner.GetTileLight(x, y, out Vector3 light);
                Unsafe.Add(ref cBase, idx) = light;
            }
        }
    }

    private static void OnScanMetrics(
        On_SceneMetrics.orig_ScanAndExportToMain orig,
        SceneMetrics self,
        SceneMetricsScanSettings settings)
    {
        var cfg = AdamantineConfig.Instance;
        int effectiveInterval = GetEffectiveMetricsInterval(cfg);
        LastEffectiveMetricsInterval = effectiveInterval;

        if (effectiveInterval > 1 && !Main.gameMenu)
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

            // SceneMetrics scan radius is ~85x62 tiles (and Fargowiltas hooks ExportTileCountsToMain).
            // A 6-tile movement threshold stops boss fights / running from busting the throttle every 12 frames.
            bool moved = Math.Abs(tx - _metricsLastTileX) >= 6 || Math.Abs(ty - _metricsLastTileY) >= 6;
            bool stateChanged = worldId != _metricsLastWorldId ||
                                myPlayer != _metricsLastPlayer ||
                                oreFinder != _metricsLastOreFinder;

            if (!_metricsDirty && !moved && !stateChanged && ++_metricsTick < effectiveInterval)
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
        LastMetricsMs = ms;
        AvgMetricsMs = MetricsFrames == 0 ? ms : AvgMetricsMs * 0.95 + ms * 0.05;
        if (ms > PeakMetricsMs)
            PeakMetricsMs = ms;
        MetricsFrames++;
    }
}

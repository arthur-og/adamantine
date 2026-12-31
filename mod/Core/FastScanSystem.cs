#nullable enable
using System;
using System.Collections.Generic;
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
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.WorldBuilding;

namespace Adamantine.Core;

/// <summary>
/// Measures and optimizes Lighting Phases #1, #2, and #3 with zero heap allocations:
/// - Phase #1: LightingEngine.ExportToMiniMap (single-threaded P-core direct loop skipping zero-light
///   unexplored map tiles + smart interval throttle staggered against Phase #2).
/// - Phase #2: SceneMetrics.ScanAndExportToMain (direct loop reading TileType once, zero
///   Rectangle.Contains/null checks, O(1) music-box &amp; ModTile.NearbyEffects dispatch, plus
///   smart interval throttle preserving Fargowiltas ExportTileCountsToMain hook).
/// - Phase #3: TileLightScanner.ExportTo (inlined GetTileMask, 3-band split y-loop with hoisted
///   column bounds, IL-verified underground/surface/underworld fast-paths including modded
///   non-emissive walls and surface opaque walls).
/// </summary>
public sealed class FastScanSystem : ModSystem
{
    private delegate void OrigExportToMiniMap(LightingEngine self);
    private delegate void HookExportToMiniMap(OrigExportToMiniMap orig, LightingEngine self);

    private static Hook? _miniMapHook;

    // Zero-alloc TileLightScanner.ExportTo bindings (reflection-once, cleared on Unload)
    private static Func<TileLightScanner, int, int, bool>? _isTileNullOrTouchingNull;
    private static Action<TileLightScanner, bool>? _setDrawInvisibleWalls;
    private static bool _scanFastReady;

    // Zero-alloc LightingEngine.ExportToMiniMap bindings
    private static Func<LightingEngine, LightMap?>? _getEngineActiveLightMap;
    private static Func<LightingEngine, Rectangle>? _getEngineActiveArea;
    private static Func<WorldMap, MapTile[,]?>? _getWorldMapTiles;
    private static bool _miniMapFastReady;

    // Zero-alloc SceneMetrics.ScanAndExportToMain bindings
    private static Func<SceneMetrics, int[]?>? _getMetricsTileCounts;
    private static Func<SceneMetrics, int[]?>? _getMetricsLiquidCounts;
    private static Func<SceneMetrics, List<Point>?>? _getMetricsOreLocations;
    private static Action<SceneMetrics>? _metricsReset;
    private static Action<SceneMetrics>? _metricsExportTileCounts;
    private static Action<SceneMetrics>? _metricsUpdateOreFinder;
    private static FieldInfo? _hookNearbyEffectsField;
    private static FieldInfo? _tileToMusicField;
    private static bool _metricsFastReady;
    private static bool[]? _tileHasModNearbyEffects;
    private static bool[]? _tileHasMusicBox;
    private static bool[]? _isSpecialBiomeTile;
    private static bool[]? _isSpecialVisualTile;
    private static int _cachedMusicBoxKeyCount = -1;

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
    private static bool _ctxDrawInvisWalls;

    // Exact 20 vanilla glowing wall IDs from TileLightScanner.ApplyWallLight (tModLoader v2026.10.3.1 IL).
    private static readonly int[] GlowingVanillaWallIds =
    {
        33, 44, 137,
        153, 154, 155, 156,
        164, 165, 166,
        174, 175, 176,
        182,
        341, 342, 343, 344, 345, 346,
    };

    private static readonly Type[] NearbyEffectsParamTypes =
        { typeof(int), typeof(int), typeof(bool) };
    private static readonly Type[] ModifyLightParamTypes =
        { typeof(int), typeof(int), typeof(float).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() };

    private static bool[]? _nonEmissiveWall;
    private static bool[]? _waterStyleEmitsLight;
    private static bool _hasGlobalWallModifyLight;
    private static Func<int>? _getHerosLightStrength;
    internal static bool HerosLightHackWhitelisted { get; private set; }
    internal static bool ZeroSkipAllowedByWalls => !_hasGlobalWallModifyLight;
    internal static bool LastFrameZeroSkipActive { get; private set; }
    private static Action<int, int, int, bool>[]? _cachedNearbyHooksRef;
    private static Action<int, int, int, bool>? _workshopNearbyHook;
    private static Action<int, int, int, bool>? _fargoNearbyHook;
    private static Action<int, int, int, bool>? _fargoSoulsEmodeHook;
    private static Action<int, int, int, bool>? _spiritMossHook;
    private static Action<int, int, int, bool>? _spiritStargrassHook;
    private static Action<int, int, int, bool>? _spiritTileEventsHook;
    private static Func<object?>? _getSpiritTileEventsOnNearby;
    private static Func<bool>? _getSpiritInNeonMoss;
    private static Func<bool>? _getSoulsEternityModeForScan;
    private static int[]? _fargoBuffStationTileToItem;
    private static Action<int, int, int, bool>[]? _otherNearbyHooks;
    private static bool _ctxWaterEmitsLight;
    private static int _ctxSurfaceY;
    private static int _ctxUnderworldY;
    private static bool[]? _ctxTileLighted;
    private static bool[]? _ctxTileNoSunLight;
    private static bool[]? _ctxTileBlockLight;
    private static bool[]? _ctxWallLight;
    private static bool[]? _ctxAllowLightInWater;
    private static bool[]? _ctxNonEmissiveWall;
    private static Vector3 _ctxSkyLight;
    private static Vector3 _ctxHellLight;
    private static bool _ctxAllowZeroSkip;
    private static bool _ctxAllowSurfaceSkip;
    private static long _scanZeroSkippedFrame;

    // Phase #3 telemetry (TileLightScanner.ExportTo)
    internal static long ScanFrames { get; private set; }
    internal static long ScanFastFrames { get; private set; }
    internal static long ScanZeroSkipped { get; private set; }
    internal static long ScanTotalTiles { get; private set; }
    internal static double LastScanMs { get; private set; }
    internal static double AvgScanMs { get; private set; }
    internal static double PeakScanMs { get; private set; }

    // Phase #2 telemetry (SceneMetrics.ScanAndExportToMain + ExportTileCountsToMain split)
    internal static long MetricsFrames { get; private set; }
    internal static long MetricsFastFrames { get; private set; }
    internal static long MetricsSkipped { get; private set; }
    internal static int LastEffectiveMetricsInterval { get; private set; }
    internal static double LastMetricsMs { get; private set; }
    internal static double AvgMetricsMs { get; private set; }
    internal static double PeakMetricsMs { get; private set; }
    internal static long ExportCountsFrames { get; private set; }
    internal static double AvgExportCountsMs { get; private set; }
    internal static double PeakExportCountsMs { get; private set; }

    // Phase #1 telemetry (LightingEngine.ExportToMiniMap)
    internal static long MiniMapFrames { get; private set; }
    internal static long MiniMapFastFrames { get; private set; }
    internal static long MiniMapZeroSkipped { get; private set; }
    internal static long MiniMapSkipped { get; private set; }
    internal static double AvgMiniMapMs { get; private set; }
    internal static double PeakMiniMapMs { get; private set; }

    private static int _exportInUse;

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
        AdamantineConfig.RefreshCachedFlags();
        _getHerosLightStrength = null;
        HerosLightHackWhitelisted = false;
        LastFrameZeroSkipActive = false;
        _cachedNearbyHooksRef = null;
        _workshopNearbyHook = null;
        _fargoNearbyHook = null;
        _fargoSoulsEmodeHook = null;
        _spiritMossHook = null;
        _spiritStargrassHook = null;
        _spiritTileEventsHook = null;
        _getSpiritTileEventsOnNearby = null;
        _getSpiritInNeonMoss = null;
        _getSoulsEternityModeForScan = null;
        _fargoBuffStationTileToItem = null;
        _otherNearbyHooks = null;
        BindTileLightScannerHelpers();
        BindMiniMapHelpers();
        BindSceneMetricsHelpers();
        LightMapAccess.EnsureInitialized();

        On_TileLightScanner.ExportTo += OnExportTo;
        On_SceneMetrics.ScanAndExportToMain += OnScanMetrics;
        On_SceneMetrics.ExportTileCountsToMain += OnExportTileCounts;
        System.Threading.Volatile.Write(ref _exportInUse, 0);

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

    public override void OnWorldLoad()
    {
        if (Main.dedServ)
            return;

        ResetWorldThrottleState();
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        ResetWorldThrottleState();
    }

    private static void ResetWorldThrottleState()
    {
        _metricsTick = 0;
        _metricsLastTileX = int.MinValue;
        _metricsLastTileY = int.MinValue;
        _metricsLastWorldId = int.MinValue;
        _metricsLastPlayer = -1;
        _metricsLastOreFinder = false;
        _metricsDirty = true;

        _miniMapTick = 0;
        _miniMapDeferredForMetrics = false;
        _miniMapLastTileX = int.MinValue;
        _miniMapLastTileY = int.MinValue;
        _miniMapLastWorldId = int.MinValue;
        _miniMapDirty = true;
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        ResetWorldThrottleState();
        System.Threading.Volatile.Write(ref _exportInUse, 0);

        _miniMapHook?.Dispose();
        _miniMapHook = null;

        On_TileLightScanner.ExportTo -= OnExportTo;
        On_SceneMetrics.ScanAndExportToMain -= OnScanMetrics;
        On_SceneMetrics.ExportTileCountsToMain -= OnExportTileCounts;

        _isTileNullOrTouchingNull = null;
        _setDrawInvisibleWalls = null;
        _scanFastReady = false;

        _getEngineActiveLightMap = null;
        _getEngineActiveArea = null;
        _getWorldMapTiles = null;
        _miniMapFastReady = false;

        _getMetricsTileCounts = null;
        _getMetricsLiquidCounts = null;
        _getMetricsOreLocations = null;
        _metricsReset = null;
        _metricsExportTileCounts = null;
        _metricsUpdateOreFinder = null;
        _hookNearbyEffectsField = null;
        _tileToMusicField = null;
        _metricsFastReady = false;
        _tileHasModNearbyEffects = null;
        _tileHasMusicBox = null;
        _isSpecialBiomeTile = null;
        _isSpecialVisualTile = null;
        _cachedMusicBoxKeyCount = -1;

        _ctxScanner = null;
        _ctxColors = null;
        _ctxMask = null;
        _ctxTileLighted = null;
        _ctxTileNoSunLight = null;
        _ctxTileBlockLight = null;
        _ctxWallLight = null;
        _ctxAllowLightInWater = null;
        _ctxNonEmissiveWall = null;
        _nonEmissiveWall = null;
        _waterStyleEmitsLight = null;
        _hasGlobalWallModifyLight = false;
        _getHerosLightStrength = null;
        HerosLightHackWhitelisted = false;
        LastFrameZeroSkipActive = false;
        _cachedNearbyHooksRef = null;
        _workshopNearbyHook = null;
        _fargoNearbyHook = null;
        _fargoSoulsEmodeHook = null;
        _spiritMossHook = null;
        _spiritStargrassHook = null;
        _spiritTileEventsHook = null;
        _getSpiritTileEventsOnNearby = null;
        _getSpiritInNeonMoss = null;
        _getSoulsEternityModeForScan = null;
        _fargoBuffStationTileToItem = null;
        _otherNearbyHooks = null;
        _ctxWaterEmitsLight = false;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        BuildNonEmissiveWallTable();
        BuildSceneMetricsTables();
        BuildWaterStyleLightTable();
    }

    private static void BuildWaterStyleLightTable()
    {
        try
        {
            WaterStylesLoader loader = LoaderManager.Get<WaterStylesLoader>();
            PropertyInfo? totalProp = typeof(Loader).GetProperty("TotalCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            int totalCount = totalProp?.GetValue(loader) is int tc ? tc : loader.VanillaCount;
            int total = Math.Max(WaterStyleID.Count, totalCount);
            var emits = new bool[total];
            int emissiveCount = 0;

            for (int id = 0; id < total; id++)
            {
                ModWaterStyle? mws = loader.Get(id);
                if (mws is null)
                    continue;

                Type t = mws.GetType();
                bool implementsWaterLight = false;
                foreach (Type iface in t.GetInterfaces())
                {
                    if (iface.Name == "IWaterStyleModifyLight")
                    {
                        implementsWaterLight = true;
                        break;
                    }
                }
                if (!implementsWaterLight)
                    continue;

                try
                {
                    bool hasActiveBody = false;
                    foreach (MethodInfo mi in t.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (mi.Name != "ModifyLight")
                            continue;
                        if (mi.DeclaringType?.Name == "CalamityModWaterStyle")
                            continue;
                        byte[]? ilBytes = mi.GetMethodBody()?.GetILAsByteArray();
                        if (ilBytes is null || ilBytes.Length > 1)
                        {
                            hasActiveBody = true;
                            break;
                        }
                    }
                    emits[id] = hasActiveBody;
                    if (hasActiveBody)
                        emissiveCount++;
                }
                catch
                {
                    emits[id] = true;
                    emissiveCount++;
                }
            }

            _waterStyleEmitsLight = emits;
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Water light scan: {emissiveCount} emissive water styles preserved; non-emissive water eligible for zero-light skip.");
        }
        catch
        {
            _waterStyleEmitsLight = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsWaterStyleEmissive(int style)
    {
        bool[]? table = _waterStyleEmitsLight;
        return table is null || (uint)style >= (uint)table.Length || table[style];
    }

    private static void BuildNonEmissiveWallTable()
    {
        int totalWalls = Math.Max(WallID.Count, WallLoader.WallCount);
        var table = new bool[totalWalls];
        for (int w = 0; w < WallID.Count; w++)
            table[w] = true;

        foreach (int id in GlowingVanillaWallIds)
        {
            if ((uint)id < (uint)totalWalls)
                table[id] = false;
        }

        // Extend to modded walls that do NOT override ModWall.ModifyLight.
        for (int w = WallID.Count; w < totalWalls; w++)
        {
            try
            {
                ModWall? mw = WallLoader.GetWall(w);
                if (mw is null)
                {
                    table[w] = true;
                    continue;
                }
                MethodInfo? mi = mw.GetType().GetMethod(
                    nameof(ModWall.ModifyLight),
                    BindingFlags.Instance | BindingFlags.Public,
                    binder: null,
                    types: ModifyLightParamTypes,
                    modifiers: null);
                table[w] = mi is null || mi.GetBaseDefinition().DeclaringType == mi.DeclaringType;
            }
            catch
            {
                table[w] = false;
            }
        }

        _nonEmissiveWall = table;

        // Detect any GlobalWall overriding ModifyLight via WallLoader's precomputed HookModifyLight array.
        _getHerosLightStrength = null;
        HerosLightHackWhitelisted = false;
        bool anyUnknown = true;
        Assembly? herosAsm = null;
        try
        {
            FieldInfo? hookField = typeof(WallLoader).GetField("HookModifyLight", BindingFlags.Static | BindingFlags.NonPublic);
            if (hookField?.GetValue(null) is Array hooks)
            {
                if (hooks.Length == 0)
                {
                    anyUnknown = false;
                }
                else
                {
                    anyUnknown = false;
                    foreach (object? item in hooks)
                    {
                        if (item is not Delegate d)
                        {
                            anyUnknown = true;
                            break;
                        }
                        string? typeName = d.Target?.GetType().FullName ?? d.Method.DeclaringType?.FullName;
                        if (!IsAllowedGlobalWallModifyLight(typeName))
                        {
                            anyUnknown = true;
                            break;
                        }
                        herosAsm = d.Target?.GetType().Assembly ?? d.Method.DeclaringType?.Assembly;
                    }
                }
            }
        }
        catch
        {
            anyUnknown = true;
        }

        if (!anyUnknown && herosAsm is not null)
        {
            try
            {
                Type? lightHackType = herosAsm.GetType("HEROsMod.HEROsModServices.LightHack");
                FieldInfo? strengthField = lightHackType?.GetField("LightStrength", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (strengthField is not null && strengthField.FieldType == typeof(int))
                {
                    _getHerosLightStrength = Expression.Lambda<Func<int>>(Expression.Field(null, strengthField)).Compile();
                    _hasGlobalWallModifyLight = false;
                    HerosLightHackWhitelisted = true;
                    Adamantine.Instance?.Logger.Info(
                        "[Adamantine] Whitelisted HEROsMod LightHackGlobalWall.ModifyLight (dynamic LightStrength == 0 gate); zero-light scan skip active.");
                }
                else
                {
                    _hasGlobalWallModifyLight = true;
                }
            }
            catch
            {
                _hasGlobalWallModifyLight = true;
            }
        }
        else
        {
            _hasGlobalWallModifyLight = anyUnknown;
        }

        if (_hasGlobalWallModifyLight)
        {
            Adamantine.Instance?.Logger.Info("[Adamantine] GlobalWall.ModifyLight detected; underground zero-light skip disabled for parity.");
        }
    }

    internal static bool IsAllowedGlobalWallModifyLight(string? typeName) =>
        typeName == "HEROsMod.HEROsModServices.LightHackGlobalWall";

    internal static bool ShouldAllowZeroSkipTest(bool hasUnknownGlobalWall, bool hasHerosLightHack, int herosLightStrength) =>
        !hasUnknownGlobalWall && (!hasHerosLightHack || herosLightStrength <= 0);

    internal static int ClassifyNearbyHookType(string? typeName) => typeName switch
    {
        "UnCalamityModMusic.Common.WorkshopDetection" => 1,
        "Fargowiltas.Tiles.FargoGlobalTile" or "Fargowiltas.Content.Items.Tiles.FargoGlobalTile" => 2,
        "FargowiltasSouls.Content.Items.Placables.EModeGlobalTile" => 3,
        "SpiritReforged.Content.Underground.Moss.MossAmbience" => 4,
        "SpiritReforged.Content.Forest.Stargrass.StargrassTreeGlowEffects" => 5,
        "SpiritReforged.Common.TileCommon.TileEvents" => 6,
        _ => 0,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsFargoNearbyTile(int type, bool closer, bool[]? torchSet)
    {
        if (type is 125 or 287 or 354 or 377 or 464)
            return true;
        int[]? stations = _fargoBuffStationTileToItem;
        if (stations is not null && (uint)type < (uint)stations.Length && stations[type] != -1)
            return true;
        return closer && torchSet is not null && (uint)type < (uint)torchSet.Length && torchSet[type];
    }

    private static void EnsureNearbyHooksClassified(Action<int, int, int, bool>[] hookNearby)
    {
        if (ReferenceEquals(hookNearby, _cachedNearbyHooksRef))
            return;

        Action<int, int, int, bool>? workshop = null;
        Action<int, int, int, bool>? fargo = null;
        Action<int, int, int, bool>? fargoEmode = null;
        Action<int, int, int, bool>? spiritMoss = null;
        Action<int, int, int, bool>? spiritStargrass = null;
        Action<int, int, int, bool>? spiritTileEvents = null;
        List<Action<int, int, int, bool>>? others = null;

        for (int i = 0; i < hookNearby.Length; i++)
        {
            Action<int, int, int, bool> d = hookNearby[i];
            string? typeName = d.Target?.GetType().FullName ?? d.Method.DeclaringType?.FullName;
            switch (ClassifyNearbyHookType(typeName))
            {
                case 1 when workshop is null:
                    workshop = d;
                    break;
                case 2 when fargo is null:
                    fargo = d;
                    break;
                case 3 when fargoEmode is null:
                    fargoEmode = d;
                    break;
                case 4 when spiritMoss is null:
                    spiritMoss = d;
                    break;
                case 5 when spiritStargrass is null:
                    spiritStargrass = d;
                    break;
                case 6 when spiritTileEvents is null:
                    spiritTileEvents = d;
                    break;
                default:
                    others ??= new List<Action<int, int, int, bool>>();
                    others.Add(d);
                    break;
            }
        }

        _workshopNearbyHook = workshop;
        _fargoNearbyHook = fargo;
        _fargoSoulsEmodeHook = fargoEmode;
        _spiritMossHook = spiritMoss;
        _spiritStargrassHook = spiritStargrass;
        _spiritTileEventsHook = spiritTileEvents;
        _otherNearbyHooks = others is null ? Array.Empty<Action<int, int, int, bool>>() : others.ToArray();
        _cachedNearbyHooksRef = hookNearby;
    }

    private static void BuildSceneMetricsTables()
    {
        _fargoBuffStationTileToItem = null;
        _getSpiritTileEventsOnNearby = null;
        _getSpiritInNeonMoss = null;
        _getSoulsEternityModeForScan = null;
        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            if (ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) && fargo.Code is not null)
            {
                Type? setsType = fargo.Code.GetType("Fargowiltas.Common.Systems.Collections.FargoTileSets");
                _fargoBuffStationTileToItem = setsType?.GetField("BuffStationTileToItem", sflags)?.GetValue(null) as int[];
            }
            if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) && souls.Code is not null)
            {
                MethodInfo? emodeGetter = souls.Code.GetType("FargowiltasSouls.Core.ModeHandler")?.GetProperty("EternityMode", sflags)?.GetMethod;
                if (emodeGetter is not null)
                    _getSoulsEternityModeForScan = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), emodeGetter);
            }
            if (ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) && spirit.Code is not null)
            {
                FieldInfo? onNearbyField = spirit.Code.GetType("SpiritReforged.Common.TileCommon.TileEvents")?.GetField("OnNearby", sflags);
                if (onNearbyField is not null)
                    _getSpiritTileEventsOnNearby = Expression.Lambda<Func<object?>>(
                        Expression.Convert(Expression.Field(null, onNearbyField), typeof(object))).Compile();
                MethodInfo? neonGetter = spirit.Code.GetType("SpiritReforged.Content.Underground.Moss.NeonMossScene")?.GetProperty("InNeonMoss", sflags)?.GetMethod;
                if (neonGetter is not null)
                    _getSpiritInNeonMoss = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), neonGetter);
            }
        }
        catch { }

        int tileCount = TileLoader.TileCount;
        var modNearby = new bool[tileCount];
        for (int t = TileID.Count; t < tileCount; t++)
        {
            try
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null)
                    continue;
                MethodInfo? mi = mt.GetType().GetMethod(
                    nameof(ModTile.NearbyEffects),
                    BindingFlags.Instance | BindingFlags.Public,
                    binder: null,
                    types: NearbyEffectsParamTypes,
                    modifiers: null);
                if (mi is not null && mi.DeclaringType != typeof(ModTile))
                    modNearby[t] = true;
            }
            catch
            {
                modNearby[t] = true;
            }
        }
        _tileHasModNearbyEffects = modNearby;

        // Precompute single-lookup special tile mask for BiomeScan (99.5% of terrain tiles skip all branches).
        var specialBiome = new bool[tileCount];
        bool[] isDesertSand = TileID.Sets.isDesertBiomeSand;
        short[] orePriority = Main.tileOreFinderPriority;
        for (int t = 0; t < tileCount; t++)
        {
            if (modNearby[t] ||
                ((uint)t < (uint)isDesertSand.Length && isDesertSand[t]) ||
                ((uint)t < (uint)orePriority.Length && orePriority[t] != 0) ||
                IsFargoNearbyTile(t, false, null) ||
                t is 5 or 42 or 49 or 91 or 215 or 237 or 372 or 405 or 506 or 646)
            {
                specialBiome[t] = true;
            }
        }
        _isSpecialBiomeTile = specialBiome;

        RefreshMusicBoxTable();
    }

    private static void RefreshMusicBoxTable()
    {
        int tileCount = TileLoader.TileCount;
        if (_tileHasMusicBox is null || _tileHasMusicBox.Length < tileCount)
            _tileHasMusicBox = new bool[tileCount];
        else
            Array.Clear(_tileHasMusicBox, 0, _tileHasMusicBox.Length);

        if (_tileToMusicField?.GetValue(null) is Dictionary<int, Dictionary<int, int>> map)
        {
            foreach (int key in map.Keys)
            {
                if ((uint)key < (uint)_tileHasMusicBox.Length)
                    _tileHasMusicBox[key] = true;
            }
            _cachedMusicBoxKeyCount = map.Count;
        }

        // Precompute single-lookup special tile mask for VisualScan (99%+ of terrain tiles skip all branches).
        var specialVisual = new bool[tileCount];
        bool[]? modNearby = _tileHasModNearbyEffects;
        bool[] clockSet = TileID.Sets.Clock;
        bool[] torchSet = TileID.Sets.Torch;
        bool[] frameImportant = Main.tileFrameImportant;
        for (int t = 0; t < tileCount; t++)
        {
            if ((modNearby is not null && (uint)t < (uint)modNearby.Length && modNearby[t]) ||
                _tileHasMusicBox[t] ||
                ((uint)t < (uint)clockSet.Length && clockSet[t]) ||
                ((uint)t < (uint)frameImportant.Length && frameImportant[t]) ||
                IsFargoNearbyTile(t, true, torchSet) ||
                t is 5 or 139 or 207 or 237 or 410 or 480 or 509 or 657 or 658)
            {
                specialVisual[t] = true;
            }
        }
        _isSpecialVisualTile = specialVisual;
    }

    internal static bool ScanFastReady => _scanFastReady;
    internal static bool MiniMapFastReady => _miniMapFastReady;
    internal static bool MetricsFastReady => _metricsFastReady;
    internal static void EnsureBindingsForTest()
    {
        BindTileLightScannerHelpers();
        BindMiniMapHelpers();
        BindSceneMetricsHelpers();
    }

    private static void BindTileLightScannerHelpers()
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            MethodInfo? nullMethod = typeof(TileLightScanner).GetMethod("IsTileNullOrTouchingNull", flags);
            FieldInfo? invField = typeof(TileLightScanner).GetField("_drawInvisibleWalls", flags);

            if (nullMethod is null || invField is null)
            {
                _scanFastReady = false;
                return;
            }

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

    private static void BindMiniMapHelpers()
    {
        try
        {
            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo? lmField = typeof(LightingEngine).GetField("_activeLightMap", instFlags);
            FieldInfo? areaField = typeof(LightingEngine).GetField("_activeProcessedArea", instFlags);
            FieldInfo? tilesField = typeof(WorldMap).GetField("_tiles", instFlags);
            if (lmField is null || areaField is null || tilesField is null)
            {
                _miniMapFastReady = false;
                return;
            }

            _getEngineActiveLightMap = LightMapAccess.CompileFieldGetter<LightingEngine, LightMap?>(lmField);
            _getEngineActiveArea = LightMapAccess.CompileFieldGetter<LightingEngine, Rectangle>(areaField);
            _getWorldMapTiles = LightMapAccess.CompileFieldGetter<WorldMap, MapTile[,]?>(tilesField);
            _miniMapFastReady = true;
        }
        catch
        {
            _miniMapFastReady = false;
        }
    }

    private static void BindSceneMetricsHelpers()
    {
        try
        {
            const BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;

            FieldInfo? tcField = typeof(SceneMetrics).GetField("_tileCounts", instNonPub);
            FieldInfo? lcField = typeof(SceneMetrics).GetField("_liquidCounts", instNonPub);
            FieldInfo? oreField = typeof(SceneMetrics).GetField("_oreFinderTileLocations", instNonPub);
            MethodInfo? resetMethod = typeof(SceneMetrics).GetMethod("Reset", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo? exportCountsMethod = typeof(SceneMetrics).GetMethod("ExportTileCountsToMain", instNonPub);
            MethodInfo? oreMethod = typeof(SceneMetrics).GetMethod("UpdateOreFinderData", instNonPub);
            _hookNearbyEffectsField = typeof(TileLoader).GetField("HookNearbyEffects", statNonPub);
            _tileToMusicField = typeof(MusicLoader).GetField("tileToMusic", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (tcField is null || lcField is null || oreField is null || resetMethod is null ||
                exportCountsMethod is null || oreMethod is null || _hookNearbyEffectsField is null || _tileToMusicField is null)
            {
                _metricsFastReady = false;
                return;
            }

            _getMetricsTileCounts = LightMapAccess.CompileFieldGetter<SceneMetrics, int[]?>(tcField);
            _getMetricsLiquidCounts = LightMapAccess.CompileFieldGetter<SceneMetrics, int[]?>(lcField);
            _getMetricsOreLocations = LightMapAccess.CompileFieldGetter<SceneMetrics, List<Point>?>(oreField);
            _metricsReset = resetMethod.CreateDelegate<Action<SceneMetrics>>();
            _metricsExportTileCounts = exportCountsMethod.CreateDelegate<Action<SceneMetrics>>();
            _metricsUpdateOreFinder = oreMethod.CreateDelegate<Action<SceneMetrics>>();
            _metricsFastReady = true;
        }
        catch
        {
            _metricsFastReady = false;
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
        ScanZeroSkipped = 0;
        ScanTotalTiles = 0;
        LastScanMs = 0.0;
        AvgScanMs = 0.0;
        PeakScanMs = 0.0;

        MetricsFrames = 0;
        MetricsFastFrames = 0;
        MetricsSkipped = 0;
        LastEffectiveMetricsInterval = 0;
        LastMetricsMs = 0.0;
        AvgMetricsMs = 0.0;
        PeakMetricsMs = 0.0;
        ExportCountsFrames = 0;
        AvgExportCountsMs = 0.0;
        PeakExportCountsMs = 0.0;

        MiniMapFrames = 0;
        MiniMapFastFrames = 0;
        MiniMapZeroSkipped = 0;
        MiniMapSkipped = 0;
        AvgMiniMapMs = 0.0;
        PeakMiniMapMs = 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEffectiveMetricsInterval(AdamantineConfig? cfg)
    {
        int interval = Math.Clamp(cfg?.SceneMetricsInterval ?? 1, 1, 16);
        if (interval == 1 && FastDustSystem.IsBossActive)
            interval = 4; // 15 Hz during boss combat; instant refresh on >=12 tile move / world / ore-finder change.
        int govMin = FrameBudgetGovernorSystem.MinMetricsInterval;
        if (interval < govMin)
            interval = govMin;
        return (interval > 1 && LastMetricsMs > 3.0) ? Math.Min(interval * 2, 12) : interval;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MovedFar(int x, int y, int lastX, int lastY, int threshold) =>
        Math.Abs((long)x - lastX) >= threshold || Math.Abs((long)y - lastY) >= threshold;

    private static void OnExportToMiniMap(OrigExportToMiniMap orig, LightingEngine self)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig(self);
            return;
        }

        var cfg = AdamantineConfig.Instance;
        int interval = Math.Clamp(cfg?.MiniMapUpdateInterval ?? 4, 1, 12);
        int govMin = FrameBudgetGovernorSystem.MinMiniMapInterval;
        if (interval < govMin)
            interval = govMin;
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

            bool movedFar = MovedFar(tx, ty, _miniMapLastTileX, _miniMapLastTileY, 12);
            bool worldChanged = worldId != _miniMapLastWorldId;

            bool metricsMoved = MovedFar(tx, ty, _metricsLastTileX, _metricsLastTileY, 12);
            bool metricsDue = _metricsDirty ||
                              metricsMoved ||
                              worldId != _metricsLastWorldId ||
                              Main.myPlayer != _metricsLastPlayer ||
                              player.accOreFinder != _metricsLastOreFinder ||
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

        long t0 = Stopwatch.GetTimestamp();
        if (_miniMapFastReady && AdamantineConfig.FastLightScanEnabled && TryRunFastExportToMiniMap(self))
        {
            MiniMapFastFrames++;
        }
        else
        {
            bool singleThread = cfg?.SingleThreadLightScan ?? false;
            bool prev = FastParallel.ForceTasksOnCallingThread;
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
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        AvgMiniMapMs = MiniMapFrames == 0 ? ms : AvgMiniMapMs * 0.95 + ms * 0.05;
        if (ms > PeakMiniMapMs)
            PeakMiniMapMs = ms;
        MiniMapFrames++;
    }

    private static bool TryRunFastExportToMiniMap(LightingEngine self)
    {
        if (!Main.mapEnabled)
            return true;

        Rectangle activeArea = _getEngineActiveArea!(self);
        if (activeArea.Width <= 0 || activeArea.Height <= 0)
            return true;

        LightMap? map = _getEngineActiveLightMap!(self);
        WorldMap? worldMap = Main.Map;
        if (map is null || worldMap is null)
            return false;

        MapTile[,]? mapTiles = _getWorldMapTiles!(worldMap);
        if (mapTiles is null || !LightMapAccess.TryGetMapBuffers(map, out Vector3[] colors, out _, out int mapW, out int mapH))
            return false;

        Rectangle area = new Rectangle(activeArea.X + 28, activeArea.Y + 28, activeArea.Width - 56, activeArea.Height - 56);
        Rectangle worldBounds = new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY);
        worldBounds.Inflate(-40, -40);
        area = Rectangle.Intersect(area, worldBounds);

        Main.mapMinX = area.Left;
        Main.mapMinY = area.Top;
        Main.mapMaxX = area.Right;
        Main.mapMaxY = area.Bottom;

        if (area.Left >= area.Right || area.Top >= area.Bottom)
        {
            Main.updateMap = true;
            return true;
        }

        int ax = activeArea.X;
        int ay = activeArea.Y;
        int maxX = mapTiles.GetLength(0);
        int maxY = mapTiles.GetLength(1);
        if (area.Left < ax || area.Top < ay || area.Right > ax + mapW || area.Bottom > ay + mapH)
            return false;
        if ((long)mapW * mapH > colors.Length)
            return false;
        if (area.Right > maxX || area.Bottom > maxY)
            return false;

        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        long zeroSkipped = 0;

        // Single-threaded P-core column-major pass: zero closure/delegate alloc, zero E-core wakeup,
        // and skips UpdateLighting completely on unexplored pitch-black tiles.
        for (int x = area.Left; x < area.Right; x++)
        {
            int colBase = (x - ax) * mapH - ay;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                Vector3 c = Unsafe.Add(ref cBase, colBase + y);
                if (c.X <= 0f && c.Y <= 0f && c.Z <= 0f)
                {
                    if (mapTiles[x, y].Light == 0)
                    {
                        zeroSkipped++;
                        continue;
                    }
                    worldMap.UpdateLighting(x, y, 0);
                    continue;
                }

                float m = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
                int bi = (int)(m * 255f);
                byte b = bi >= 255 ? (byte)255 : (bi <= 0 ? (byte)0 : (byte)bi);
                if (b == 0 && mapTiles[x, y].Light == 0)
                {
                    zeroSkipped++;
                    continue;
                }

                worldMap.UpdateLighting(x, y, b);
            }
        }

        MiniMapZeroSkipped += zeroSkipped;
        Main.updateMap = true;
        return true;
    }

    private static void OnExportTo(
        On_TileLightScanner.orig_ExportTo orig,
        TileLightScanner self,
        Rectangle area,
        LightMap outputMap,
        TileLightScannerOptions options)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig(self, area, outputMap, options);
            return;
        }

        var cfg = AdamantineConfig.Instance;
        bool singleThread = cfg?.SingleThreadLightScan ?? false;
        Vector3[] colors = null!;
        LightMaskMode[] mask = null!;
        int mapW = 0;
        int mapH = 0;
        bool useFastExport = AdamantineConfig.FastLightScanEnabled &&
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
                int xStart = Math.Max(area.Left, area.X);
                int xEnd = Math.Min(area.Right, area.X + mapW);
                int yStart = Math.Max(area.Top, area.Y);
                int yEndInclusive = Math.Min(area.Bottom - 1, area.Y + mapH - 1);

                _setDrawInvisibleWalls!(self, options.DrawInvisibleWalls);
                if (xStart < xEnd && yStart <= yEndInclusive)
                {
                    if (System.Threading.Interlocked.CompareExchange(ref _exportInUse, 1, 0) != 0)
                    {
                        orig(self, area, outputMap!, options);
                        return;
                    }
                    try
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
                        _ctxDrawInvisWalls = options.DrawInvisibleWalls;
                        _ctxSurfaceY = (int)Main.worldSurface;
                        _ctxUnderworldY = Main.UnderworldLayer;
                        _ctxTileLighted = Main.tileLighted;
                        _ctxTileNoSunLight = Main.tileNoSunLight;
                        _ctxTileBlockLight = Main.tileBlockLight;
                        _ctxWallLight = Main.wallLight;
                        _ctxAllowLightInWater = TileID.Sets.AllowLightInWater;
                        _ctxNonEmissiveWall = _nonEmissiveWall;
                        bool herosActive = _getHerosLightStrength is not null && _getHerosLightStrength() > 0;
                        _ctxAllowZeroSkip = !_hasGlobalWallModifyLight && !herosActive && _nonEmissiveWall is not null;
                        LastFrameZeroSkipActive = _ctxAllowZeroSkip;
                        _ctxWaterEmitsLight = IsWaterStyleEmissive(Main.waterStyle);
                        _ctxAllowSurfaceSkip = _ctxAllowZeroSkip &&
                                               !Main.remixWorld &&
                                               _ctxWallLight is not null &&
                                               _ctxWallLight.Length > 0 &&
                                               _ctxWallLight[0];
                        float sMul = 1f - Main.shimmerDarken;
                        _ctxSkyLight = new Vector3(
                            MathF.Max(0f, (Main.tileColor.R / 255f) * sMul),
                            MathF.Max(0f, (Main.tileColor.G / 255f) * sMul),
                            MathF.Max(0f, (Main.tileColor.B / 255f) * sMul));
                        float hell = 0.55f + (float)Math.Sin(Main.GlobalTimeWrappedHourly * 2f) * 0.08f;
                        _ctxHellLight = new Vector3(hell, hell * 0.6f, hell * 0.2f);
                        _scanZeroSkippedFrame = 0;

                        if (singleThread || prev)
                            ExportColumns(xStart, xEnd, null);
                        else
                            FastParallel.For(xStart, xEnd, ExportColumnsAction);

                        ScanZeroSkipped += _scanZeroSkippedFrame;
                        ScanTotalTiles += (long)(xEnd - xStart) * (yEndInclusive - yStart + 1);
                    }
                    finally
                    {
                        _ctxScanner = null;
                        _ctxColors = null;
                        _ctxMask = null;
                        _ctxTileLighted = null;
                        _ctxTileNoSunLight = null;
                        _ctxTileBlockLight = null;
                        _ctxWallLight = null;
                        _ctxAllowLightInWater = null;
                        _ctxNonEmissiveWall = null;
                        System.Threading.Volatile.Write(ref _exportInUse, 0);
                    }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static LightMaskMode ComputeTileMaskInline(Tile tile, bool[] tileBlockLight, bool drawInvis)
    {
        if (tile.HasTile)
        {
            int tt = tile.TileType;
            if ((uint)tt < (uint)tileBlockLight.Length && tileBlockLight[tt] &&
                (!tile.IsTileInvisible || drawInvis) &&
                tt != 131 && !tile.IsActuated && !tile.IsHalfBlock && tile.Slope == SlopeType.Solid)
            {
                return LightMaskMode.Solid;
            }
        }

        if (tile.LiquidAmount > 128)
        {
            int lt = tile.LiquidType;
            if (lt == LiquidID.Water)
                return LightMaskMode.Water;
            if (lt == LiquidID.Honey)
                return LightMaskMode.Honey;
        }

        return LightMaskMode.None;
    }

    private static void ExportColumns(int xFromInclusive, int xToExclusive, object? context)
    {
        TileLightScanner scanner = _ctxScanner!;
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(_ctxColors!);
        ref LightMaskMode mBase = ref MemoryMarshal.GetArrayDataReference(_ctxMask!);
        int ax = _ctxAreaX;
        int ay = _ctxAreaY;
        int yStart = _ctxYStart;
        int yEndInclusive = _ctxYEndInclusive;
        int mapH = _ctxMapHeight;
        int maxX2 = _ctxMaxTilesX - 2;
        int maxY2 = _ctxMaxTilesY - 2;
        int surfaceY = _ctxSurfaceY;
        int underworldY = _ctxUnderworldY;
        bool drawInvis = _ctxDrawInvisWalls;
        bool[] tileBlockLight = _ctxTileBlockLight!;
        bool[]? tileLighted = _ctxTileLighted;
        bool[]? tileNoSunLight = _ctxTileNoSunLight;
        bool[]? wallLight = _ctxWallLight;
        bool[]? allowLightInWater = _ctxAllowLightInWater;
        bool[]? nonEmissiveWall = _ctxNonEmissiveWall;
        Vector3 skyLight = _ctxSkyLight;
        Vector3 hellLight = _ctxHellLight;
        bool allowZeroSkip = _ctxAllowZeroSkip && tileLighted is not null && nonEmissiveWall is not null;
        bool waterEmitsLight = _ctxWaterEmitsLight;
        bool allowSurfaceSkip = _ctxAllowSurfaceSkip && allowZeroSkip && tileNoSunLight is not null && wallLight is not null && allowLightInWater is not null;
        int tileLightedLen = tileLighted?.Length ?? 0;
        int tileNoSunLen = tileNoSunLight?.Length ?? 0;
        int wallLightLen = wallLight?.Length ?? 0;
        int allowWaterLen = allowLightInWater?.Length ?? 0;
        int nonEmissiveWallLen = nonEmissiveWall?.Length ?? 0;
        long localSkipped = 0;
        Func<TileLightScanner, int, int, bool> isNullOrTouching = _isTileNullOrTouchingNull!;

        // Vertical band boundaries (split once outside inner loops -> zero per-tile band branches)
        int surfEnd = Math.Min(yEndInclusive, surfaceY);
        int ugStart = Math.Max(yStart, surfaceY + 1);
        int ugEnd = Math.Min(yEndInclusive, underworldY);
        int hellStart = Math.Max(yStart, underworldY + 1);

        for (int x = xFromInclusive; x < xToExclusive; x++)
        {
            int colBase = (x - ax) * mapH - ay;
            bool colAllInterior = maxX2 > 0 && maxY2 > 0 && (uint)(x - 1) < (uint)maxX2 && yStart >= 1 && yEndInclusive <= maxY2;

            // Band 1: Surface (y <= surfaceY)
            for (int y = yStart; y <= surfEnd; y++)
            {
                int idx = colBase + y;
                if (!colAllInterior && isNullOrTouching(scanner, x, y))
                {
                    Unsafe.Add(ref mBase, idx) = LightMaskMode.None;
                    Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                    continue;
                }

                Tile tile = Main.tile[x, y];
                Unsafe.Add(ref mBase, idx) = ComputeTileMaskInline(tile, tileBlockLight, drawInvis);

                if (allowSurfaceSkip)
                {
                    int wt = tile.WallType;
                    if ((uint)wt < (uint)nonEmissiveWallLen && nonEmissiveWall![wt])
                    {
                        if (!tile.HasTile)
                        {
                            if (tile.LiquidAmount == 0 && !tile.IsHalfBlock && !tile.IsWallInvisible &&
                                !(wt >= 88 && wt <= 93) && wt != 241)
                            {
                                bool isSkyWall = ((uint)wt < (uint)wallLightLen && wallLight![wt]) || wt == 73 || wt == 227;
                                Unsafe.Add(ref cBase, idx) = isSkyWall ? skyLight : Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                        else if ((tile.LiquidAmount == 0 || (tile.LiquidType == LiquidID.Water && !waterEmitsLight)) &&
                                 !tile.IsActuated && tile.Slope == SlopeType.Solid && !tile.IsHalfBlock && !tile.IsTileInvisible)
                        {
                            int tt = tile.TileType;
                            if ((uint)tt < (uint)tileLightedLen && !tileLighted![tt] &&
                                (uint)tt < (uint)tileNoSunLen && tileNoSunLight![tt] &&
                                (uint)tt < (uint)allowWaterLen && !allowLightInWater![tt])
                            {
                                Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                    }
                }

                scanner.GetTileLight(x, y, out Vector3 light);
                Unsafe.Add(ref cBase, idx) = light;
            }

            // Band 2: Underground (surfaceY < y <= underworldY)
            for (int y = ugStart; y <= ugEnd; y++)
            {
                int idx = colBase + y;
                if (!colAllInterior && isNullOrTouching(scanner, x, y))
                {
                    Unsafe.Add(ref mBase, idx) = LightMaskMode.None;
                    Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                    continue;
                }

                Tile tile = Main.tile[x, y];
                Unsafe.Add(ref mBase, idx) = ComputeTileMaskInline(tile, tileBlockLight, drawInvis);

                if (allowZeroSkip)
                {
                    int wt = tile.WallType;
                    if ((uint)wt < (uint)nonEmissiveWallLen && nonEmissiveWall![wt])
                    {
                        if (!tile.HasTile)
                        {
                            if (tile.LiquidAmount == 0 || (tile.LiquidType == LiquidID.Water && !waterEmitsLight))
                            {
                                Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                        else if (tile.LiquidAmount == 0 || (tile.LiquidType == LiquidID.Water && !waterEmitsLight))
                        {
                            int tt = tile.TileType;
                            if ((uint)tt < (uint)tileLightedLen && !tileLighted![tt])
                            {
                                Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                    }
                }

                scanner.GetTileLight(x, y, out Vector3 light);
                Unsafe.Add(ref cBase, idx) = light;
            }

            // Band 3: Underworld (y > underworldY)
            for (int y = hellStart; y <= yEndInclusive; y++)
            {
                int idx = colBase + y;
                if (!colAllInterior && isNullOrTouching(scanner, x, y))
                {
                    Unsafe.Add(ref mBase, idx) = LightMaskMode.None;
                    Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                    continue;
                }

                Tile tile = Main.tile[x, y];
                Unsafe.Add(ref mBase, idx) = ComputeTileMaskInline(tile, tileBlockLight, drawInvis);

                if (allowZeroSkip)
                {
                    int wt = tile.WallType;
                    if ((uint)wt < (uint)nonEmissiveWallLen && nonEmissiveWall![wt])
                    {
                        if (!tile.HasTile)
                        {
                            if (tile.LiquidAmount == 0 && !tile.IsHalfBlock && !tile.IsWallInvisible &&
                                wallLight is not null && !(wt >= 88 && wt <= 93))
                            {
                                bool isHellSkyWall = ((uint)wt < (uint)wallLightLen && wallLight[wt]) || wt == 73 || wt == 227;
                                Unsafe.Add(ref cBase, idx) = isHellSkyWall ? hellLight : Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                        else if ((tile.LiquidAmount == 0 || (tile.LiquidType == LiquidID.Water && !waterEmitsLight)) &&
                                 !tile.IsActuated && tile.Slope == SlopeType.Solid && !tile.IsHalfBlock && !tile.IsTileInvisible && tileNoSunLight is not null)
                        {
                            int tt = tile.TileType;
                            if ((uint)tt < (uint)tileLightedLen && !tileLighted![tt] &&
                                (uint)tt < (uint)tileNoSunLen && tileNoSunLight[tt])
                            {
                                Unsafe.Add(ref cBase, idx) = Vector3.Zero;
                                localSkipped++;
                                continue;
                            }
                        }
                    }
                }

                scanner.GetTileLight(x, y, out Vector3 light);
                Unsafe.Add(ref cBase, idx) = light;
            }
        }

        if (localSkipped != 0)
            System.Threading.Interlocked.Add(ref _scanZeroSkippedFrame, localSkipped);
    }

    internal static bool CanSkipWaterScanTest(
        bool allowZeroSkip,
        bool hasTile,
        byte liquidAmount,
        int liquidType,
        bool waterStyleEmitsLight,
        bool wallNonEmissive,
        bool tileLighted)
    {
        if (!allowZeroSkip || !wallNonEmissive)
            return false;
        if (!hasTile)
            return liquidAmount == 0 || (liquidType == LiquidID.Water && !waterStyleEmitsLight);
        return (liquidAmount == 0 || (liquidType == LiquidID.Water && !waterStyleEmitsLight)) && !tileLighted;
    }

    internal static int ClassifySurfaceSkipTest(
        bool allowSurfaceSkip,
        int y,
        int surfaceY,
        byte liquidAmount,
        ushort wallType,
        bool isNonEmissiveWall,
        bool isWallLight,
        bool hasTile,
        bool isHalfOrSlopeOrInvis,
        bool isTileLighted,
        bool isTileNoSunLight,
        bool allowLightInWater)
    {
        // Returns: 0 = call orig, 1 = skyLight, 2 = Vector3.Zero
        if (!allowSurfaceSkip || y > surfaceY || liquidAmount != 0 || !isNonEmissiveWall)
            return 0;
        if (!hasTile)
        {
            if (isHalfOrSlopeOrInvis || (wallType >= 88 && wallType <= 93) || wallType == 241)
                return 0;
            return (isWallLight || wallType == 73 || wallType == 227) ? 1 : 2;
        }
        if (isHalfOrSlopeOrInvis || isTileLighted || !isTileNoSunLight || allowLightInWater)
            return 0;
        return 2;
    }

    internal static bool CanSkipHellSolidTest(
        bool allowZeroSkip,
        int y,
        int underworldY,
        byte liquidAmount,
        bool isNonEmissiveVanillaWall,
        bool hasTile,
        bool isFullSolid,
        bool isTileLighted,
        bool isTileNoSunLight)
    {
        return allowZeroSkip &&
               y > underworldY &&
               liquidAmount == 0 &&
               isNonEmissiveVanillaWall &&
               hasTile &&
               isFullSolid &&
               !isTileLighted &&
               isTileNoSunLight;
    }

    internal static int ClassifyHellOpenAirSkipTest(
        bool allowZeroSkip,
        int y,
        int underworldY,
        byte liquidAmount,
        ushort wallType,
        bool isNonEmissiveWall,
        bool isWallLight,
        bool isHalfOrWallInvis,
        bool hasTile)
    {
        // Returns: 0 = call orig, 1 = hellLight, 2 = Vector3.Zero
        if (!allowZeroSkip || y <= underworldY || hasTile || liquidAmount != 0 ||
            !isNonEmissiveWall || isHalfOrWallInvis || (wallType >= 88 && wallType <= 93))
            return 0;
        return (isWallLight || wallType == 73 || wallType == 227) ? 1 : 2;
    }

    internal static bool CanSkipGetTileLightTest(
        bool allowZeroSkip,
        int y,
        int surfaceY,
        int underworldY,
        byte liquidAmount,
        bool isNonEmissiveVanillaWall,
        bool hasTile,
        bool isTileLighted)
    {
        if (!allowZeroSkip || y <= surfaceY || y > underworldY || liquidAmount != 0 || !isNonEmissiveVanillaWall)
            return false;
        return !hasTile || !isTileLighted;
    }

    private static void OnScanMetrics(
        On_SceneMetrics.orig_ScanAndExportToMain orig,
        SceneMetrics self,
        SceneMetricsScanSettings settings)
    {
        if (!ReferenceEquals(self, Main.SceneMetrics) || !AdamantineConfig.MasterEnabled)
        {
            orig(self, settings);
            return;
        }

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

            bool moved = MovedFar(tx, ty, _metricsLastTileX, _metricsLastTileY, 12);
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
        if (_metricsFastReady && AdamantineConfig.FastLightScanEnabled && TryRunFastScanMetrics(self, settings))
        {
            MetricsFastFrames++;
        }
        else
        {
            orig(self, settings);
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        LastMetricsMs = ms;
        AvgMetricsMs = MetricsFrames == 0 ? ms : AvgMetricsMs * 0.95 + ms * 0.05;
        if (ms > PeakMetricsMs)
            PeakMetricsMs = ms;
        MetricsFrames++;
    }

    internal static bool TryRunFastScanMetrics(SceneMetrics self, SceneMetricsScanSettings settings)
    {
        int[]? tileCounts = _getMetricsTileCounts!(self);
        int[]? liquidCounts = _getMetricsLiquidCounts!(self);
        List<Point>? oreFinderLocations = _getMetricsOreLocations!(self);
        if (tileCounts is null || liquidCounts is null || oreFinderLocations is null)
            return false;

        if (_hookNearbyEffectsField?.GetValue(null) is not Action<int, int, int, bool>[] hookNearby)
            return false;

        Dictionary<int, Dictionary<int, int>>? tileToMusic =
            _tileToMusicField?.GetValue(null) as Dictionary<int, Dictionary<int, int>>;
        if (tileToMusic is not null && tileToMusic.Count != _cachedMusicBoxKeyCount)
            RefreshMusicBoxTable();

        bool[]? modNearby = _tileHasModNearbyEffects;
        bool[]? hasMusicBox = _tileHasMusicBox;
        int modNearbyLen = modNearby?.Length ?? 0;
        int musicBoxLen = hasMusicBox?.Length ?? 0;
        EnsureNearbyHooksClassified(hookNearby);
        Action<int, int, int, bool>? workshopHook = _workshopNearbyHook;
        Action<int, int, int, bool>? fargoHook = _fargoNearbyHook;
        Action<int, int, int, bool>? fargoEmodeHook = _fargoSoulsEmodeHook;
        if (fargoEmodeHook is not null && _getSoulsEternityModeForScan is not null && !_getSoulsEternityModeForScan())
            fargoEmodeHook = null;
        Action<int, int, int, bool>? spiritMossHook = _spiritMossHook;
        if (spiritMossHook is not null && (Main.gamePaused || (_getSpiritInNeonMoss is not null && !_getSpiritInNeonMoss())))
            spiritMossHook = null;
        Action<int, int, int, bool>? spiritStargrassHook = _spiritStargrassHook;
        Action<int, int, int, bool>? spiritTileEventsHook = _spiritTileEventsHook;
        if (spiritTileEventsHook is not null && _getSpiritTileEventsOnNearby is not null && _getSpiritTileEventsOnNearby() is null)
            spiritTileEventsHook = null;
        Action<int, int, int, bool>[] otherHooks = _otherNearbyHooks ?? Array.Empty<Action<int, int, int, bool>>();
        int otherLen = otherHooks.Length;
        bool[] torchSet = TileID.Sets.Torch;

        _metricsReset!(self);
        int waterCandles = 0;
        int peaceCandles = 0;
        int shadowCandles = 0;
        bool scanOreFinder = settings.ScanOreFinderData;
        if (scanOreFinder)
            oreFinderLocations.Clear();

        SystemLoader.ResetNearbyTileEffects();

        bool[] isDesertSand = TileID.Sets.isDesertBiomeSand;
        short[] orePriority = Main.tileOreFinderPriority;
        bool[] clockSet = TileID.Sets.Clock;
        ItemID.BannerEffect[] bannerStrength = ItemID.Sets.BannerStrength;
        bool[] npcBannerBuff = self.NPCBannerBuff;

        bool[]? specialBiome = _isSpecialBiomeTile;
        bool[]? specialVisual = _isSpecialVisualTile;
        int specialBiomeLen = specialBiome?.Length ?? 0;
        int specialVisualLen = specialVisual?.Length ?? 0;
        bool[] frameImportant = Main.tileFrameImportant;
        int frameImpLen = frameImportant.Length;
        bool fastBiomeSkip = otherLen == 0 && spiritTileEventsHook is null && specialBiome is not null;
        bool fastVisualSkip = otherLen == 0 && spiritTileEventsHook is null && spiritMossHook is null && specialVisual is not null;

        if (settings.BiomeScanCenterPositionInWorld.HasValue)
        {
            Point center = settings.BiomeScanCenterPositionInWorld.Value.ToTileCoordinates();
            Rectangle rect = WorldUtils.ClampToWorld(new Rectangle(
                center.X - Main.buffScanAreaWidth / 2,
                center.Y - Main.buffScanAreaHeight / 2,
                Main.buffScanAreaWidth,
                Main.buffScanAreaHeight));

            bool anyActiveBiomeTile = false;
            Tilemap tiles = Main.tile;
            for (int x = rect.Left; x < rect.Right; x++)
            {
                for (int y = rect.Top; y < rect.Bottom; y++)
                {
                    Tile tile = tiles[x, y];
                    if (!tile.HasTile)
                    {
                        if (tile.LiquidAmount > 0)
                            liquidCounts[tile.LiquidType]++;
                        continue;
                    }

                    anyActiveBiomeTile = true;
                    ushort type = tile.TileType;
                    if (fastBiomeSkip && (uint)type < (uint)specialBiomeLen && !specialBiome![type])
                    {
                        tileCounts[type]++;
                        continue;
                    }

                    if (!isDesertSand[type] || !WorldGen.oceanDepths(x, y))
                        tileCounts[type]++;

                    switch (type)
                    {
                        case 215:
                            if (tile.TileFrameY < 36)
                                self.HasCampfire = true;
                            break;
                        case 49:
                            if (tile.TileFrameX < 18)
                                waterCandles++;
                            break;
                        case 372:
                            if (tile.TileFrameX < 18)
                                peaceCandles++;
                            break;
                        case 646:
                            if (tile.TileFrameX < 18)
                                shadowCandles++;
                            break;
                        case 405:
                            if (tile.TileFrameX < 54)
                                self.HasCampfire = true;
                            break;
                        case 506:
                            if (tile.TileFrameX < 72)
                                self.HasCatBast = true;
                            break;
                        case 42:
                            short fy = tile.TileFrameY;
                            if (fy >= 324 && fy <= 358)
                                self.HasHeartLantern = true;
                            if (fy >= 252 && fy <= 286)
                                self.HasStarInBottle = true;
                            break;
                        case 91:
                            if (tile.TileFrameX >= 396 || tile.TileFrameY >= 54)
                            {
                                int banner = tile.TileFrameX / 18 - 21;
                                for (int by = tile.TileFrameY; by >= 54; by -= 54)
                                    banner += 111;
                                int itemId = Item.BannerToItem(banner);
                                if (Utils.IndexInRange(bannerStrength, itemId) && bannerStrength[itemId].Enabled &&
                                    (uint)banner < (uint)npcBannerBuff.Length)
                                {
                                    npcBannerBuff[banner] = true;
                                    self.hasBanner = true;
                                }
                            }
                            break;
                    }

                    if (scanOreFinder && orePriority[type] != 0)
                        oreFinderLocations.Add(new Point(x, y));

                    if ((uint)type < (uint)modNearbyLen && modNearby![type])
                        TileLoader.GetTile(type)?.NearbyEffects(x, y, closer: false);

                    if (fargoHook is not null && IsFargoNearbyTile(type, false, torchSet))
                        fargoHook(x, y, type, false);

                    if (fargoEmodeHook is not null && type == 237)
                        fargoEmodeHook(x, y, type, false);

                    if (spiritStargrassHook is not null && type == 5)
                        spiritStargrassHook(x, y, type, false);

                    if (spiritTileEventsHook is not null)
                        spiritTileEventsHook(x, y, type, false);

                    for (int h = 0; h < otherLen; h++)
                        otherHooks[h](x, y, type, false);
                }
            }

            if (anyActiveBiomeTile && workshopHook is not null)
                workshopHook(0, 0, 0, false);
        }

        if (settings.VisualScanArea.HasValue)
        {
            Rectangle vRect = WorldUtils.ClampToWorld(settings.VisualScanArea.Value);
            Tilemap tiles = Main.tile;
            for (int x = vRect.Left; x < vRect.Right; x++)
            {
                for (int y = vRect.Top; y < vRect.Bottom; y++)
                {
                    Tile tile = tiles[x, y];
                    if (!tile.HasTile)
                        continue;

                    ushort type = tile.TileType;
                    if (fastVisualSkip && (uint)type < (uint)specialVisualLen && !specialVisual![type])
                        continue;

                    if (clockSet[type])
                        self.HasClock = true;

                    switch (type)
                    {
                        case 139:
                            if (tile.TileFrameX >= 36)
                                self.ActiveMusicBox = tile.TileFrameY / 36;
                            break;
                        case 207:
                            if (tile.TileFrameY >= 72)
                            {
                                self.ActiveFountainColor = (tile.TileFrameX / 36) switch
                                {
                                    0 => 0,
                                    1 => 12,
                                    2 => 3,
                                    3 => 5,
                                    4 => 2,
                                    5 => 10,
                                    6 => 4,
                                    7 => 9,
                                    8 => 8,
                                    9 => 6,
                                    _ => -1,
                                };
                            }
                            break;
                        case 410:
                            if (tile.TileFrameY >= 56)
                                self.ActiveMonolithType = tile.TileFrameX / 36;
                            break;
                        case 509:
                            if (tile.TileFrameY >= 56)
                                self.ActiveMonolithType = 4;
                            break;
                        case 480:
                            if (tile.TileFrameY >= 54)
                                self.BloodMoonMonolith = true;
                            break;
                        case 657:
                            if (tile.TileFrameY >= 54)
                                self.EchoMonolith = true;
                            break;
                        case 658:
                            self.ShimmerMonolithState = tile.TileFrameY / 54;
                            break;
                    }

                    if (tileToMusic is not null &&
                        (uint)type < (uint)musicBoxLen &&
                        hasMusicBox![type] &&
                        tile.TileFrameX == 36 &&
                        tileToMusic.TryGetValue(type, out Dictionary<int, int>? frameMap) &&
                        frameMap.TryGetValue(tile.TileFrameY, out int music))
                    {
                        self.ActiveMusicBox = music;
                    }

                    if ((uint)type < (uint)modNearbyLen && modNearby![type])
                        TileLoader.GetTile(type)?.NearbyEffects(x, y, closer: true);

                    // UnCalamityModMusic.WorkshopDetection only queries crafting stations (all tileFrameImportant == true);
                    // skipping terrain blocks eliminates ~15,000 List<Vector2>.Add calls & ~10 MB/s of GC churn per second.
                    if (workshopHook is not null && (uint)type < (uint)frameImpLen && frameImportant[type])
                        workshopHook(x, y, type, true);

                    if (fargoHook is not null && IsFargoNearbyTile(type, true, torchSet))
                        fargoHook(x, y, type, true);

                    if (fargoEmodeHook is not null && type == 237)
                        fargoEmodeHook(x, y, type, true);

                    if (spiritMossHook is not null)
                        spiritMossHook(x, y, type, true);

                    if (spiritStargrassHook is not null && type == 5)
                        spiritStargrassHook(x, y, type, true);

                    if (spiritTileEventsHook is not null)
                        spiritTileEventsHook(x, y, type, true);

                    for (int h = 0; h < otherLen; h++)
                        otherHooks[h](x, y, type, true);
                }
            }
        }

        self.WaterCandleCount = waterCandles;
        self.PeaceCandleCount = peaceCandles;
        self.ShadowCandleCount = shadowCandles;
        _metricsExportTileCounts!(self);
        self.CanPlayCreditsRoll = self.ActiveMusicBox == 85;
        if (scanOreFinder)
            _metricsUpdateOreFinder!(self);
        SystemLoader.TileCountsAvailable(tileCounts);
        return true;
    }

    private static void OnExportTileCounts(On_SceneMetrics.orig_ExportTileCountsToMain orig, SceneMetrics self)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig(self);
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        AvgExportCountsMs = ExportCountsFrames == 0 ? ms : AvgExportCountsMs * 0.95 + ms * 0.05;
        if (ms > PeakExportCountsMs)
            PeakExportCountsMs = ms;
        ExportCountsFrames++;
    }
}

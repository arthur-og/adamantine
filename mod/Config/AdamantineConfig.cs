#nullable enable
using System.ComponentModel;
using Adamantine.Core;
using Terraria.ModLoader.Config;

namespace Adamantine.Config;

public sealed class AdamantineConfig : ModConfig
{
    public override ConfigScope Mode => ConfigScope.ClientSide;

    public static AdamantineConfig? Instance { get; private set; }

    // Cached hot-path flags refreshed in OnLoaded/OnChanged and /adamantine toggles
    // to eliminate repeated static property reads inside per-tile loops.
    internal static bool MasterEnabled = true;
    internal static bool ShowToggleButtonEnabled;
    internal static bool FastLightEnabled = true;
    internal static bool FastColorSliceEnabled = true;
    internal static bool FastPlotTileEnabled = true;
    internal static bool FastRenderBlackEnabled = true;
    internal static bool FastRenderWallsEnabled = true;
    internal static bool FastLightScanEnabled = true;
    internal static bool FastBlackSolidCullEnabled = true;
    internal static bool FastSlicedTileEnabled = true;
    internal static bool FastLiquidEnabled = true;
    internal static bool FastBackgroundCullEnabled = true;
    internal static bool FastGoreCullingEnabled = true;
    internal static bool FastDustCullingEnabled = true;
    internal static bool FastWeatherEnabled = true;
    internal static bool SpatialGridEnabled = true;
    internal static bool BossAutoBoostEnabled = true;
    internal static bool FastFnaBatchEnabled = true;
    internal static bool FrameBudgetGovernorEnabled = true;
    internal static float TargetFrameBudgetMsCached = 15.0f;

    internal static void ClearInstance()
    {
        Instance = null;
        MasterEnabled = true;
        ShowToggleButtonEnabled = false;
        FastLightEnabled = true;
        FastColorSliceEnabled = true;
        FastPlotTileEnabled = true;
        FastRenderBlackEnabled = true;
        FastRenderWallsEnabled = true;
        FastLightScanEnabled = true;
        FastBlackSolidCullEnabled = true;
        FastSlicedTileEnabled = true;
        FastLiquidEnabled = true;
        FastBackgroundCullEnabled = true;
        FastGoreCullingEnabled = true;
        FastDustCullingEnabled = true;
        FastWeatherEnabled = true;
        SpatialGridEnabled = true;
        BossAutoBoostEnabled = true;
        FastFnaBatchEnabled = true;
        FrameBudgetGovernorEnabled = true;
        TargetFrameBudgetMsCached = 15.0f;
    }

    internal static void RefreshCachedFlags()
    {
        AdamantineConfig? cfg = Instance;
        if (cfg is null)
            return;

        bool master = cfg.EnableAdamantine;
        MasterEnabled = master;
        ShowToggleButtonEnabled = cfg.ShowToggleButton;
        FastLightEnabled = master && cfg.EnableFastLight;
        FastColorSliceEnabled = master && cfg.EnableFastColorSlice;
        FastPlotTileEnabled = master && cfg.EnableFastPlotTile;
        FastRenderBlackEnabled = master && cfg.EnableFastRenderBlack;
        FastRenderWallsEnabled = master && cfg.EnableFastRenderWalls;
        FastLightScanEnabled = master && cfg.EnableFastLightScan;
        FastBlackSolidCullEnabled = master && cfg.EnableFastBlackSolidCull;
        FastSlicedTileEnabled = master && cfg.EnableFastSlicedTile;
        FastLiquidEnabled = master && cfg.EnableFastLiquid;
        FastBackgroundCullEnabled = master && cfg.EnableFastBackgroundCull;
        FastGoreCullingEnabled = master && cfg.EnableFastGoreCulling;
        FastDustCullingEnabled = master && cfg.EnableFastDustCulling;
        FastWeatherEnabled = master && cfg.EnableFastWeather;
        SpatialGridEnabled = master && cfg.EnableSpatialGrid;
        BossAutoBoostEnabled = master && cfg.EnableBossAutoBoost;
        FastFnaBatchEnabled = master && cfg.EnableFastFnaBatch;
        FrameBudgetGovernorEnabled = master && cfg.EnableFrameBudgetGovernor;
        TargetFrameBudgetMsCached = System.Math.Clamp(cfg.TargetFrameBudgetMs, 8.0f, 25.0f);
    }

    internal static void SetMasterEnabled(bool enabled)
    {
        MasterEnabled = enabled;
        AdamantineConfig? cfg = Instance;
        if (cfg is not null)
        {
            cfg.EnableAdamantine = enabled;
            RefreshCachedFlags();
        }
        else
        {
            FastLightEnabled = enabled;
            FastColorSliceEnabled = enabled;
            FastPlotTileEnabled = enabled;
            FastRenderBlackEnabled = enabled;
            FastRenderWallsEnabled = enabled;
            FastLightScanEnabled = enabled;
            FastBlackSolidCullEnabled = enabled;
            FastSlicedTileEnabled = enabled;
            FastLiquidEnabled = enabled;
            FastBackgroundCullEnabled = enabled;
            FastGoreCullingEnabled = enabled;
            FastDustCullingEnabled = enabled;
            FastWeatherEnabled = enabled;
            SpatialGridEnabled = enabled;
            BossAutoBoostEnabled = enabled;
            FastFnaBatchEnabled = enabled;
            FrameBudgetGovernorEnabled = enabled;
        }

        FastScanSystem.InvalidateCaches();
        FastLiquidSystem.InvalidateDedup();
        LightMapAccess.InvalidateGridCache();
        PCoreAffinitySystem.SyncMasterState(enabled && (cfg?.EnableMainThreadPCorePin ?? true));
        FastModCompatSystem.SyncMasterState(enabled);
        FrameBudgetGovernorSystem.SyncMasterState(enabled && (cfg?.EnableFrameBudgetGovernor ?? true));
        Adamantine.SyncLowLatencyGc(enabled && (cfg?.EnableLowLatencyGc ?? false));
    }

    internal static void SetShowToggleButton(bool show)
    {
        ShowToggleButtonEnabled = show;
        if (Instance is not null)
            Instance.ShowToggleButton = show;
    }

    [Header("General")]

    [DefaultValue(true)]
    public bool EnableAdamantine { get; set; } = true;

    [DefaultValue(false)]
    public bool ShowToggleButton { get; set; } = false;

    [Header("Kernels")]

    [DefaultValue(true)]
    public bool EnableFastLight { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastColorSlice { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastPlotTile { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastRenderBlack { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastRenderWalls { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastLightScan { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastBlackSolidCull { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastSlicedTile { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastLiquid { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastBackgroundCull { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastGoreCulling { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastWeather { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastFnaBatch { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFrameBudgetGovernor { get; set; } = true;

    [Range(8f, 25f)]
    [Increment(0.5f)]
    [DefaultValue(15f)]
    public float TargetFrameBudgetMs { get; set; } = 15f;

    [Range(0, 6000)]
    [Increment(200)]
    [DefaultValue(2400)]
    public int MaxOnScreenCosmeticDust { get; set; } = 2400;

    [DefaultValue(true)]
    public bool EnableBossAutoBoost { get; set; } = true;

    [Range(200, 2400)]
    [Increment(100)]
    [DefaultValue(800)]
    public int BossCosmeticDustCap { get; set; } = 800;

    [DefaultValue(true)]
    public bool EnableSpatialGrid { get; set; } = true;

    [DefaultValue(true)]
    public bool EnableFastDustCulling { get; set; } = true;

    [DefaultValue(false)]
    public bool EnableLowLatencyGc { get; set; } = false;

    [DefaultValue(true)]
    public bool EnableMainThreadPCorePin { get; set; } = true;

    [DefaultValue(false)]
    public bool SingleThreadLightScan { get; set; } = false;

    [Range(1, 16)]
    [DefaultValue(1)]
    public int SceneMetricsInterval { get; set; } = 1;

    [Range(1, 12)]
    [DefaultValue(4)]
    public int MiniMapUpdateInterval { get; set; } = 4;

    [DefaultValue(true)]
    public bool EnableSteamPresenceFix { get; set; } = true;

    [Range(200, 1200)]
    [Increment(40)]
    [DefaultValue(240)]
    public int DustCullPaddingPx { get; set; } = 240;

    [Header("Validation")]

    [DefaultValue(false)]
    public bool ParityDebugMode { get; set; } = false;

    [Range(1, 3)]
    [DefaultValue(2)]
    public int LightBlurPasses { get; set; } = 2;

    [Range(0f, 0.05f)]
    [Increment(0.0005f)]
    [DefaultValue(0.0185f)]
    public float LightZeroCutoff { get; set; } = 0.0185f;

    [Header("Threading")]

    [Range(1, 8)]
    [DefaultValue(1)]
    public int WorkerThreads { get; set; } = 1;

    public override void OnLoaded()
    {
        Instance = this;
        RefreshCachedFlags();
        Adamantine.SyncLowLatencyGc(EnableAdamantine && EnableLowLatencyGc);
        if (NativeBridge.IsReady)
        {
            EngineHost.ReconfigureWorkers((uint)System.Math.Clamp(WorkerThreads, 1, 8));
        }
    }

    public override void OnChanged()
    {
        Instance = this;
        RefreshCachedFlags();
        FastScanSystem.InvalidateCaches();
        FastLiquidSystem.InvalidateDedup();
        LightMapAccess.InvalidateGridCache();
        PCoreAffinitySystem.SyncMasterState(EnableAdamantine && EnableMainThreadPCorePin);
        FastModCompatSystem.SyncMasterState(EnableAdamantine);
        FrameBudgetGovernorSystem.SyncMasterState(EnableAdamantine && EnableFrameBudgetGovernor);
        Adamantine.SyncLowLatencyGc(EnableAdamantine && EnableLowLatencyGc);
        if (NativeBridge.IsReady)
        {
            EngineHost.ReconfigureWorkers((uint)System.Math.Clamp(WorkerThreads, 1, 8));
        }
    }
}

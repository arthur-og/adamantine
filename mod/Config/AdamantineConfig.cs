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

    internal static void ClearInstance()
    {
        Instance = null;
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
    }

    internal static void RefreshCachedFlags()
    {
        AdamantineConfig? cfg = Instance;
        if (cfg is null)
            return;

        FastLightEnabled = cfg.EnableFastLight;
        FastColorSliceEnabled = cfg.EnableFastColorSlice;
        FastPlotTileEnabled = cfg.EnableFastPlotTile;
        FastRenderBlackEnabled = cfg.EnableFastRenderBlack;
        FastRenderWallsEnabled = cfg.EnableFastRenderWalls;
        FastLightScanEnabled = cfg.EnableFastLightScan;
        FastBlackSolidCullEnabled = cfg.EnableFastBlackSolidCull;
        FastSlicedTileEnabled = cfg.EnableFastSlicedTile;
        FastLiquidEnabled = cfg.EnableFastLiquid;
        FastBackgroundCullEnabled = cfg.EnableFastBackgroundCull;
        FastGoreCullingEnabled = cfg.EnableFastGoreCulling;
        FastDustCullingEnabled = cfg.EnableFastDustCulling;
        FastWeatherEnabled = cfg.EnableFastWeather;
    }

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

    [Range(0, 6000)]
    [Increment(200)]
    [DefaultValue(2400)]
    public int MaxOnScreenCosmeticDust { get; set; } = 2400;

    [DefaultValue(false)]
    public bool EnableSpatialGrid { get; set; } = false;

    [DefaultValue(true)]
    public bool EnableFastDustCulling { get; set; } = true;

    [DefaultValue(false)]
    public bool EnableLowLatencyGc { get; set; } = false;

    [DefaultValue(true)]
    public bool EnableMainThreadPCorePin { get; set; } = true;

    [DefaultValue(false)]
    public bool SingleThreadLightScan { get; set; } = false;

    [Range(1, 16)]
    [DefaultValue(4)]
    public int SceneMetricsInterval { get; set; } = 4;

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
        if (NativeBridge.IsReady)
        {
            EngineHost.ReconfigureWorkers((uint)WorkerThreads);
        }
    }

    public override void OnChanged()
    {
        Instance = this;
        RefreshCachedFlags();
        FastScanSystem.InvalidateCaches();
        if (NativeBridge.IsReady)
        {
            EngineHost.ReconfigureWorkers((uint)WorkerThreads);
        }
    }
}

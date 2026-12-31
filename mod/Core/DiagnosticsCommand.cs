#nullable enable
using System;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace Adamantine.Core;

public sealed class DiagnosticsCommand : ModCommand
{
    public override string Command => "adamantine";
    public override CommandType Type => CommandType.Chat;
    public override string Usage => "/adamantine <status | top | diagnose [frames|now] | profile [frames] | on|off|toggle | button on|off | bossboost on|off | fna on|off | governor on|off | budget <8-25> | bench [frames] | light on|off | spatial on|off | slices on|off | sliced on|off | liquid on|off | plot on|off | black on|off | walls on|off | scan on|off | cull on|off | bg on|off | dust on|off | gore on|off | weather on|off | scan-st on|off | metrics-interval 1-16 | minimap-interval 1-12 | parity on|off|reset | reset-errors>";
    public override string Description => "Inspect and control Adamantine native acceleration kernels.";

    public override void Action(CommandCaller caller, string input, string[] args)
    {
        if (args.Length == 0 || args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            var cfg = AdamantineConfig.Instance;
            caller.Reply(
                $"[Adamantine v{Adamantine.Instance?.Version}] Master: {(AdamantineConfig.MasterEnabled ? "ON" : "OFF")} | Bridge: {NativeBridge.LastStatus} | Workers: {EngineHost.WorkerThreads} | " +
                $"FastLight: {(cfg?.EnableFastLight ?? true)} (disabledByErr={FastLightSystem.SessionDisabledByError})",
                Color.LightCyan);
            caller.Reply(
                $"[Adamantine] Frames: native={FastLightSystem.NativeFrames}, fallback={FastLightSystem.FallbackFrames} | " +
                $"Blur({FastLightSystem.LastWidth}x{FastLightSystem.LastHeight}): avg={FastLightSystem.AvgBlurUs:F0}us last={FastLightSystem.LastBlurUs:F0}us | " +
                $"Parity: samples={FastLightSystem.ParitySamples}, worst={FastLightSystem.ParityWorstMaxError:E3}",
                Color.LightGray);
            caller.Reply(
                $"[Adamantine] P1 MiniMap(int={cfg?.MiniMapUpdateInterval ?? 4},fast={FastScanSystem.MiniMapFastFrames},zSkip={FastScanSystem.MiniMapZeroSkipped}): avg={FastScanSystem.AvgMiniMapMs:F2}ms peak={FastScanSystem.PeakMiniMapMs:F2}ms skip={FastScanSystem.MiniMapSkipped} | " +
                $"P2 Metrics(int={cfg?.SceneMetricsInterval ?? 1},eff={FastScanSystem.LastEffectiveMetricsInterval},fast={FastScanSystem.MetricsFastFrames}): avg={FastScanSystem.AvgMetricsMs:F2}ms peak={FastScanSystem.PeakMetricsMs:F2}ms skip={FastScanSystem.MetricsSkipped} (counts={FastScanSystem.AvgExportCountsMs:F2}/{FastScanSystem.PeakExportCountsMs:F2}ms)",
                Color.LightGray);
            caller.Reply(
                $"[Adamantine] P3 Scan(ST={cfg?.SingleThreadLightScan ?? false}, fast={FastScanSystem.ScanFastFrames}/{FastScanSystem.ScanFrames}, skip={(FastScanSystem.LastFrameZeroSkipActive ? "on" : "off")}{(FastScanSystem.HerosLightHackWhitelisted ? ",heros=wl" : "")}, zeroSkip={(FastScanSystem.ScanTotalTiles > 0 ? 100.0 * FastScanSystem.ScanZeroSkipped / FastScanSystem.ScanTotalTiles : 0.0):F0}%): avg={FastScanSystem.AvgScanMs:F2}ms last={FastScanSystem.LastScanMs:F2}ms peak={FastScanSystem.PeakScanMs:F2}ms",
                Color.LightGray);
            string solidCullCount = FastBlackSolidCullSystem.TileDrawIlCullActive && FastBlackSolidCullSystem.DrawnTiles == 0
                ? $"culled={FastBlackSolidCullSystem.CulledTiles}"
                : $"{FastBlackSolidCullSystem.CulledTiles}/{FastBlackSolidCullSystem.CulledTiles + FastBlackSolidCullSystem.DrawnTiles}";
            caller.Reply(
                $"[Adamantine] Slices(4/9/c/fb): {FastColorSliceSystem.Slice4Calls}/{FastColorSliceSystem.Slice9Calls}/{FastColorSliceSystem.CornerCalls}/{FastColorSliceSystem.SliceFallbacks} | " +
                $"PlotTile: {FastPlotTileSystem.PlotCalls} ({FastPlotTileSystem.PlotTilesVisited}) | " +
                $"SolidCull(IL={FastBlackSolidCullSystem.TileDrawIlCullActive},mod={FastBlackSolidCullSystem.ModdedCullableTileTypes}): {solidCullCount} | " +
                $"WallCull(IL={FastAllocHooksSystem.WallFastCullActive},ft={FastAllocHooksSystem.WallFullTileFastActive},out={FastAllocHooksSystem.WallOutlinesFastActive},wl={FastAllocHooksSystem.WallLoaderFastActive}): {FastAllocHooksSystem.WallCulled}",
                Color.LightGray);
            caller.Reply(
                $"[Adamantine] BgCull: {FastBackgroundCullSystem.BgCulled}/{FastBackgroundCullSystem.BgChecked}(bg0={FastBackgroundCullSystem.DrawBgZeroAllocActive},dirt={FastBackgroundCullSystem.LastBgDirtCullPatches}/2,coal={FastBackgroundCullSystem.DrawBgCoalesceActive},saved={FastBackgroundCullSystem.BgSliceDrawsSaved},il={FastAllocHooksSystem.PatchedCount}) | " +
                $"SlicedTile(il={FastSlicedTileSystem.DirectIlPatched}): {FastSlicedTileSystem.SlicedTiles}(saved={FastSlicedTileSystem.SliceDrawsSaved},fb={FastSlicedTileSystem.SlicedFallbacks}) | " +
                $"Liquid(il={FastLiquidSystem.DrawNormalLiquidsPatched},wm={FastLiquidSystem.WaveMaskUploads}/{FastLiquidSystem.WaveMaskSkipped}): prep={FastLiquidSystem.PrepareDrawRuns}(dedup={FastLiquidSystem.PrepareDrawDeduped}) | " +
                $"Paint={FastTilePaintSystem.PatchedDictCount}/4 | " +
                $"DrawBlack: avg={FastRenderBlackSystem.AvgDrawBlackMs:F2}ms peak={FastRenderBlackSystem.PeakDrawBlackMs:F2}ms | RenderWalls: {FastRenderBlackSystem.RenderWallsFrames}",
                Color.LightGray);
            caller.Reply(
                $"[Adamantine] SpatialGrid(IL={SpatialGridSystem.DamageIlPatched}): ticks={SpatialGridSystem.RebuiltTicks}, activeNPCs={SpatialGridSystem.LastActiveNpcCount}, skip={SpatialGridSystem.DamageEmptySkips}, filt={SpatialGridSystem.DamageFilteredScans}, fb={SpatialGridSystem.DamageCustomFallbacks}/{SpatialGridSystem.DamageOobFallbacks}, custom={SpatialGridSystem.CustomCollidingProjectileTypes} | " +
                $"DustCull: off={FastDustSystem.TotalCulledDust}, thin={FastDustSystem.TotalThinnedDust}, gore={FastDustSystem.TotalCulledGore}, ndSkip={FastDustSystem.NewDustOffscreenSkipped}/{FastDustSystem.NewDustCapSkipped} | Rain(d/s/c): {FastWeatherSystem.RainDrawn}/{FastWeatherSystem.RainSkippedDraw}/{FastWeatherSystem.RainCulled}",
                Color.LightGray);
            var snap = FrameBudgetGovernorSystem.GetSnapshot();
            caller.Reply(
                $"[Adamantine] Affinity: {PCoreAffinitySystem.Status} (moved={PCoreAffinitySystem.ReleasedWorkers}) | BossBoost: {(AdamantineConfig.BossAutoBoostEnabled ? "on" : "off")}(active={FastDustSystem.IsBossActive}) | " +
                $"FNA(il={FastFnaBatchSystem.FlushBatchIlPatched}/{FastFnaBatchSystem.TileDrawBatchIlPatched},skip={FastFnaBatchSystem.EmptyBatchSkips},vb0={FastFnaBatchSystem.ZeroAllocVertexBufferReads}) | " +
                $"Gov(on={AdamantineConfig.FrameBudgetGovernorEnabled},L{FrameBudgetGovernorSystem.CurrentLevel},target={AdamantineConfig.TargetFrameBudgetMsCached:F1}ms,work={snap.AvgWorkMs:F1}ms,live={snap.LiveFps:F0}FPS,P99={snap.P99Ms:F1}ms) | " +
                $"Compat(calVal={FastModCompatSystem.CalValExCacheActive}/{FastModCompatSystem.CalValExCacheHits},scene={FastModCompatSystem.SceneEffectReuseActive}/{FastModCompatSystem.SceneEffectListReuses},slope={FastModCompatSystem.SlopeCollisionZeroAllocActive},pylon={FastModCompatSystem.PylonCheckFastActive},flame={FastModCompatSystem.FargoFlameFieldSkips}) | " +
                $"Chat({FastChatTextSystem.HookedCount}/3,il={FastChatTextSystem.SnippetIlPatched},{FastChatTextSystem.FastPathDraws}/{FastChatTextSystem.FastSnippetSplits}) | Sound(ok={FastSoundSystem.IsHooked},m={FastSoundSystem.SkippedMuted},f={FastSoundSystem.SkippedFar}) | Steam: {SteamPresenceSystem.Status}",
                Color.LightGray);
            return;
        }

        if (args[0].Equals("top", StringComparison.OrdinalIgnoreCase))
        {
            var entries = new (string Name, double AvgMs, double PeakMs)[]
            {
                ("P3 LightScan", FastScanSystem.AvgScanMs, FastScanSystem.PeakScanMs),
                ("P2 Metrics", FastScanSystem.AvgMetricsMs, FastScanSystem.PeakMetricsMs),
                ("P2 ExportCounts", FastScanSystem.AvgExportCountsMs, FastScanSystem.PeakExportCountsMs),
                ("P1 MiniMap", FastScanSystem.AvgMiniMapMs, FastScanSystem.PeakMiniMapMs),
                ("P4 LightBlur", FastLightSystem.AvgBlurUs / 1000.0, FastLightSystem.LastBlurUs / 1000.0),
                ("DrawBlack", FastRenderBlackSystem.AvgDrawBlackMs, FastRenderBlackSystem.PeakDrawBlackMs),
            };
            Array.Sort(entries, static (a, b) => b.AvgMs.CompareTo(a.AvgMs));

            caller.Reply("[Adamantine Top] Measured Subsystems (sorted by avg ms):", Color.LightCyan);
            for (int i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                caller.Reply($"  {i + 1}. {e.Name}: avg={e.AvgMs:F2}ms | peak={e.PeakMs:F2}ms", Color.LightGray);
            }

            caller.Reply(
                $"[Adamantine Top] Savings: SlicedDrawsSaved={FastSlicedTileSystem.SliceDrawsSaved} | BgDrawsSaved={FastBackgroundCullSystem.BgSliceDrawsSaved} | " +
                $"SolidCulled={FastBlackSolidCullSystem.CulledTiles} | WallCulled={FastAllocHooksSystem.WallCulled} | PrepDedup={FastLiquidSystem.PrepareDrawDeduped}",
                Color.LightGreen);
            caller.Reply(
                $"[Adamantine Top] Modpack Hooks: ModsLoaded={ModLoader.Mods.Length} | P3ZeroSkip={(FastScanSystem.LastFrameZeroSkipActive ? "ON" : "OFF")}{(FastScanSystem.HerosLightHackWhitelisted ? "(HEROsMod WL)" : "")} | " +
                $"SolidIL={FastBlackSolidCullSystem.TileDrawIlCullActive}(modTiles={FastBlackSolidCullSystem.ModdedCullableTileTypes}) | " +
                $"RenderBlack/WallsIL={FastRenderBlackSystem.RenderBlackIlPatched}/{FastRenderBlackSystem.RenderWallsIlPatched} | CustomCollidingProj={SpatialGridSystem.CustomCollidingProjectileTypes}",
                Color.LightYellow);
            return;
        }

        var config = AdamantineConfig.Instance;
        switch (args[0].ToLowerInvariant())
        {
            case "on":
                AdamantineToggleUiSystem.ToggleMasterWithFeedback(true);
                break;

            case "off":
                AdamantineToggleUiSystem.ToggleMasterWithFeedback(false);
                break;

            case "toggle":
                AdamantineToggleUiSystem.ToggleMasterWithFeedback(!AdamantineConfig.MasterEnabled);
                break;

            case "button" when args.Length >= 2 && TryParseOnOff(args[1], out bool showButton):
                AdamantineConfig.SetShowToggleButton(showButton);
                caller.Reply($"[Adamantine] ShowToggleButton = {showButton}", Color.LightGreen);
                break;

            case "bossboost" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool bossBoost):
                config.EnableBossAutoBoost = bossBoost;
                AdamantineConfig.RefreshCachedFlags();
                caller.Reply($"[Adamantine] Boss Fight Auto-Boost = {(config.EnableBossAutoBoost ? "ON" : "OFF")} (bossDustCap={config.BossCosmeticDustCap})", Color.LightGreen);
                break;

            case "fna" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool fnaOn):
                config.EnableFastFnaBatch = fnaOn;
                AdamantineConfig.RefreshCachedFlags();
                FastFnaBatchSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastFnaBatch = {config.EnableFastFnaBatch} (stats reset)", Color.LightGreen);
                break;

            case "governor" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool govOn):
                config.EnableFrameBudgetGovernor = govOn;
                AdamantineConfig.RefreshCachedFlags();
                FrameBudgetGovernorSystem.SyncMasterState(AdamantineConfig.FrameBudgetGovernorEnabled);
                caller.Reply($"[Adamantine] EnableFrameBudgetGovernor = {config.EnableFrameBudgetGovernor} (target={config.TargetFrameBudgetMs:F1}ms)", Color.LightGreen);
                break;

            case "budget" when args.Length >= 2 && config is not null && float.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float budgetMs):
                config.TargetFrameBudgetMs = Math.Clamp(budgetMs, 8.0f, 25.0f);
                AdamantineConfig.RefreshCachedFlags();
                caller.Reply($"[Adamantine] TargetFrameBudgetMs = {config.TargetFrameBudgetMs:F1}ms", Color.LightGreen);
                break;

            case "diagnose":
                if (args.Length >= 2 && args[1].Equals("now", StringComparison.OrdinalIgnoreCase))
                {
                    _ = AdamantineDiagnosticsSystem.RunInstantSnapshot();
                }
                else
                {
                    int diagFrames = 180;
                    if (args.Length >= 2 && int.TryParse(args[1], out int parsedDiag))
                        diagFrames = parsedDiag;
                    if (AdamantineDiagnosticsSystem.StartCapture(diagFrames))
                        caller.Reply($"[Adamantine] Diagnostic capture started ({Math.Clamp(diagFrames, 60, 1800)} frames). JSON will save to adamantine-diagnose.json.", Color.LightCyan);
                    else
                        caller.Reply("[Adamantine] A diagnostic capture is already running.", Color.Yellow);
                }
                break;

            case "spatial" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool spatialOn):
                config.EnableSpatialGrid = spatialOn;
                AdamantineConfig.RefreshCachedFlags();
                SpatialGridSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableSpatialGrid = {config.EnableSpatialGrid} (stats reset)", Color.LightGreen);
                break;

            case "profile":
                int profFrames = 300;
                if (args.Length >= 2 && int.TryParse(args[1], out int parsedProf))
                    profFrames = parsedProf;
                if (InGameProfilerSystem.Start(profFrames))
                    caller.Reply($"[Adamantine] Live profiler started ({Math.Clamp(profFrames, 60, 1800)} frames). Fight/move normally; results print in chat & client.log.", Color.LightCyan);
                else
                    caller.Reply("[Adamantine] A profile capture is already running.", Color.Yellow);
                break;

            case "bench":
                int frames = 300;
                if (args.Length >= 2 && int.TryParse(args[1], out int parsed))
                    frames = parsed;
                if (ClientGpuBenchSystem.StartLiveBenchmark(frames))
                    caller.Reply($"[Adamantine] Live benchmark started ({Math.Clamp(frames, 60, 1800)} frames after 60 warmup). Stay in this biome/scene.", Color.LightCyan);
                else
                    caller.Reply("[Adamantine] Benchmark is already running.", Color.Yellow);
                break;

            case "light" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool lightOn):
                config.EnableFastLight = lightOn;
                AdamantineConfig.RefreshCachedFlags();
                caller.Reply($"[Adamantine] EnableFastLight = {config.EnableFastLight}", Color.LightGreen);
                break;

            case "slices" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool slicesOn):
                config.EnableFastColorSlice = slicesOn;
                AdamantineConfig.RefreshCachedFlags();
                FastColorSliceSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastColorSlice = {config.EnableFastColorSlice} (stats reset)", Color.LightGreen);
                break;

            case "plot" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool plotOn):
                config.EnableFastPlotTile = plotOn;
                AdamantineConfig.RefreshCachedFlags();
                FastPlotTileSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastPlotTile = {config.EnableFastPlotTile} (stats reset)", Color.LightGreen);
                break;

            case "black" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool blackOn):
                config.EnableFastRenderBlack = blackOn;
                AdamantineConfig.RefreshCachedFlags();
                FastRenderBlackSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastRenderBlack = {config.EnableFastRenderBlack} (stats reset)", Color.LightGreen);
                break;

            case "walls" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool wallsOn):
                config.EnableFastRenderWalls = wallsOn;
                AdamantineConfig.RefreshCachedFlags();
                FastRenderBlackSystem.ResetStats();
                FastAllocHooksSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastRenderWalls = {config.EnableFastRenderWalls} (stats reset)", Color.LightGreen);
                break;

            case "scan" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool scanOn):
                config.EnableFastLightScan = scanOn;
                AdamantineConfig.RefreshCachedFlags();
                FastScanSystem.InvalidateCaches();
                FastScanSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastLightScan = {config.EnableFastLightScan} (stats reset)", Color.LightGreen);
                break;

            case "cull" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool cullOn):
                config.EnableFastBlackSolidCull = cullOn;
                AdamantineConfig.RefreshCachedFlags();
                FastBlackSolidCullSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastBlackSolidCull = {config.EnableFastBlackSolidCull} (stats reset)", Color.LightGreen);
                break;

            case "sliced" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool slicedOn):
                config.EnableFastSlicedTile = slicedOn;
                AdamantineConfig.RefreshCachedFlags();
                FastSlicedTileSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastSlicedTile = {config.EnableFastSlicedTile} (stats reset)", Color.LightGreen);
                break;

            case "liquid" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool liquidOn):
                config.EnableFastLiquid = liquidOn;
                AdamantineConfig.RefreshCachedFlags();
                FastLiquidSystem.InvalidateDedup();
                FastLiquidSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastLiquid = {config.EnableFastLiquid} (stats reset)", Color.LightGreen);
                break;

            case "bg" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool bgOn):
                config.EnableFastBackgroundCull = bgOn;
                AdamantineConfig.RefreshCachedFlags();
                FastBackgroundCullSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastBackgroundCull = {config.EnableFastBackgroundCull} (stats reset)", Color.LightGreen);
                break;

            case "dust" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool dustOn):
                config.EnableFastDustCulling = dustOn;
                AdamantineConfig.RefreshCachedFlags();
                FastDustSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastDustCulling = {config.EnableFastDustCulling} (stats reset)", Color.LightGreen);
                break;

            case "gore" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool goreOn):
                config.EnableFastGoreCulling = goreOn;
                AdamantineConfig.RefreshCachedFlags();
                FastDustSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastGoreCulling = {config.EnableFastGoreCulling} (stats reset)", Color.LightGreen);
                break;

            case "weather" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool weatherOn):
                config.EnableFastWeather = weatherOn;
                AdamantineConfig.RefreshCachedFlags();
                FastWeatherSystem.ResetStats();
                caller.Reply($"[Adamantine] EnableFastWeather = {config.EnableFastWeather} (stats reset)", Color.LightGreen);
                break;

            case "scan-st" when args.Length >= 2 && config is not null && TryParseOnOff(args[1], out bool scanStOn):
                config.SingleThreadLightScan = scanStOn;
                FastScanSystem.ResetStats();
                caller.Reply($"[Adamantine] SingleThreadLightScan = {config.SingleThreadLightScan} (stats reset)", Color.LightGreen);
                break;

            case "metrics-interval" when args.Length >= 2 && config is not null && int.TryParse(args[1], out int mi):
                config.SceneMetricsInterval = Math.Clamp(mi, 1, 16);
                FastScanSystem.InvalidateCaches();
                FastScanSystem.ResetStats();
                caller.Reply($"[Adamantine] SceneMetricsInterval = {config.SceneMetricsInterval} (stats reset)", Color.LightGreen);
                break;

            case "minimap-interval" when args.Length >= 2 && config is not null && int.TryParse(args[1], out int mmi):
                config.MiniMapUpdateInterval = Math.Clamp(mmi, 1, 12);
                FastScanSystem.InvalidateCaches();
                FastScanSystem.ResetStats();
                caller.Reply($"[Adamantine] MiniMapUpdateInterval = {config.MiniMapUpdateInterval} (stats reset)", Color.LightGreen);
                break;

            case "parity" when args.Length >= 2 && config is not null:
                if (args[1].Equals("reset", StringComparison.OrdinalIgnoreCase))
                {
                    FastLightSystem.ResetParityStats();
                    caller.Reply("[Adamantine] Parity stats reset.", Color.LightGreen);
                }
                else if (TryParseOnOff(args[1], out bool parityOn))
                {
                    config.ParityDebugMode = parityOn;
                    caller.Reply($"[Adamantine] ParityDebugMode = {config.ParityDebugMode}", Color.LightGreen);
                }
                else
                {
                    caller.Reply("Usage: /adamantine parity <on|off|reset>", Color.Yellow);
                }
                break;

            case "reset-errors":
                FastLightSystem.ResetErrors();
                caller.Reply("[Adamantine] Error counters cleared.", Color.LightGreen);
                break;

            default:
                caller.Reply($"Usage: {Usage}", Color.Yellow);
                break;
        }
    }

    private static bool TryParseOnOff(string arg, out bool value)
    {
        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            arg == "1")
        {
            value = true;
            return true;
        }
        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            arg == "0")
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }
}

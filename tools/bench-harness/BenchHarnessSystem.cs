#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace ZBenchHarness;

/// <summary>
/// Full-spectrum headless GPU benchmark microscope.
/// Supports running multiple suites (e.g. "normal,journey") in a single tModLoader launch,
/// works identically with NO Adamantine installed or with ANY historical Adamantine version,
/// and captures frame-time percentiles (P50/P90/P95/P99/P99.9/1% low/0.1% low/jitter),
/// multi-threshold spikes, frametime histogram, full Update &amp; Draw sub-phase breakdowns,
/// RenderTarget rebuild counts, per-second time-series windows, Top-5 worst spike forensics,
/// memory/GC/entity telemetry, visual backbuffer hash, and full environment/modpack manifest.
/// </summary>
public sealed class BenchHarnessSystem : ModSystem
{
    private enum HarnessStage
    {
        Idle,
        WaitMenu,
        WaitWorldGen,
        WaitWorldEnter,
        WorldSettle,
        SetupScenario,
        Warmup,
        Measure,
        Done,
    }

    private enum MotionProfile
    {
        None,
        DescentToHell,
        HorizontalFlightSweep,
        MobileBossArena,
        BiomeGrandTour,
    }

    private sealed class ScenarioSpec
    {
        public string Id { get; init; } = "";
        public string Suite { get; init; } = "normal";
        public string BiomeKey { get; init; } = "surface_forest";
        public MotionProfile Motion { get; init; } = MotionProfile.None;
        public int WarmupFrames { get; init; } = 30;
        public int MeasureFrames { get; init; } = 150;
        public bool IsNight { get; init; }
        public bool Rain { get; init; }
        public bool Sandstorm { get; init; }
        public bool BloodMoon { get; init; }
        public int BossCount { get; init; }
        public bool ModpackBosses { get; init; }
        public bool ProjectileBarrage { get; init; }
        public bool WormCluster { get; init; }
        public bool InventoryOpen { get; init; }
        public bool StaticVisualHash { get; init; }
        public int ExtraDustPerTick { get; init; }
    }

    private struct PhaseAcc
    {
        public long TotalTicks;
        public long MaxFrameTicks;
        public long CurFrameTicks;
        public long LastFrameTicks;
        public int Calls;

        public void ResetAll()
        {
            TotalTicks = 0;
            MaxFrameTicks = 0;
            CurFrameTicks = 0;
            LastFrameTicks = 0;
            Calls = 0;
        }

        public void CommitFrame()
        {
            LastFrameTicks = CurFrameTicks;
            if (CurFrameTicks > MaxFrameTicks)
                MaxFrameTicks = CurFrameTicks;
            CurFrameTicks = 0;
        }

        public double AvgMs(int denom) =>
            denom > 0 ? TotalTicks * 1000.0 / (Stopwatch.Frequency * (double)denom) : 0.0;

        public double MaxMs() =>
            MaxFrameTicks * 1000.0 / Stopwatch.Frequency;
    }

    private struct SpikeRecord
    {
        public int Frame;
        public int Second;
        public double DtMs;
        public double UpdMs;
        public double DrawMs;
        public double AllocKb;
        public int Gc0Delta;
        public int Gc1Delta;
        public int TileX;
        public int TileY;
        public int Npcs;
        public int Projs;
        public int Dust;
        public int RtFlags; // bit0=Tiles,1=Tiles2,2=Walls,3=Bg,4=Black,5=Water
        public string TopPhase;
        public double TopPhaseMs;
    }

    private sealed class SecondBucket
    {
        public int Second;
        public int Frames;
        public double SumDtMs;
        public double MaxDtMs;
        public double SumUpdMs;
        public double SumDrawMs;
        public int Spikes25;
        public int Spikes16;
        public double SumAllocKb;
        public int Gc0;
        public int Gc1;
        public int TileX;
        public int TileY;
        public int RtRebuilds;
        public string TopPhase = "";
        public double TopPhaseMs;
    }

    private sealed class ScenarioMetrics
    {
        public string Id = "";
        public string Suite = "";
        public int WarmupFrames;
        public int MeasureFrames;
        public int TicksMeasured;

        // Frametime distribution
        public double AvgDtMs, Fps, P50Ms, P90Ms, P95Ms, P99Ms, P999Ms, MaxDtMs;
        public double Fps1Low, Fps01Low, JitterMs;
        public int Spikes16, Spikes20, Spikes25, Spikes33, Spikes50;
        public int[] Histogram = new int[7]; // <8, 8-12, 12-16.67, 16.67-20, 20-25, 25-33.33, >=33.33

        // Work totals
        public double AvgUpdateMs, MaxUpdateMs, AvgDrawMs, MaxDrawMs, AvgWorkMs;

        // Update sub-phases (avg & max ms/tick)
        public double UpdWorldAvg, UpdWorldMax;
        public double UpdWorldGenAvg, UpdWorldGenMax;
        public double UpdPlayersAvg, UpdPlayersMax;
        public double UpdNpcsAvg, UpdNpcsMax;
        public double UpdGoresAvg, UpdGoresMax;
        public double UpdProjsAvg, UpdProjsMax;
        public double UpdItemsAvg, UpdItemsMax;
        public double UpdDustsAvg, UpdDustsMax;
        public double UpdOtherAvg;

        // Draw sub-phases (avg & max ms/frame + calls)
        public double LightBlurAvg, LightBlurMax; public int LightBlurCalls;
        public double LightScanAvg, LightScanMax; public int LightScanCalls;
        public double SceneMetricsAvg, SceneMetricsMax; public int SceneMetricsCalls;
        public double RenderTilesAvg, RenderTilesMax; public int RenderTilesCalls;
        public double RenderTiles2Avg, RenderTiles2Max; public int RenderTiles2Calls;
        public double RenderWallsAvg, RenderWallsMax; public int RenderWallsCalls;
        public double RenderBgAvg, RenderBgMax; public int RenderBgCalls;
        public double RenderBlackAvg, RenderBlackMax; public int RenderBlackCalls;
        public double RenderWaterAvg, RenderWaterMax; public int RenderWaterCalls;
        public double DrawBlackAvg, DrawBlackMax; public int DrawBlackCalls;
        public double LiquidPrepAvg, LiquidPrepMax; public int LiquidPrepCalls;
        public double DrawNpcsAvg, DrawNpcsMax;
        public double DrawProjsAvg, DrawProjsMax;
        public double DrawDustAvg, DrawDustMax;
        public double DrawGoreAvg, DrawGoreMax;
        public double DrawItemsAvg, DrawItemsMax;
        public double DrawUiAvg, DrawUiMax;
        public double DrawMapAvg, DrawMapMax;
        public double DrawOtherAvg;
        public int RtRebuildsTotal;

        // Memory, GC & entities
        public double AllocKbPerFrame, AllocMaxKbFrame;
        public int Gc0, Gc1, Gc2;
        public double GcHeapStartMb, GcHeapEndMb, RssMb, PeakRssMb;
        public double AvgNpcs, AvgProjs, AvgDust, AvgGore, AvgItems;
        public int MaxNpcs, MaxProjs, MaxDust, MaxGore, MaxItems;

        // Visual hash (FNV-1a 64-bit of static backbuffer, or 0 if not static)
        public ulong VisualHash;

        // Forensics
        public List<SecondBucket> Timeline = new();
        public SpikeRecord[] TopSpikes = Array.Empty<SpikeRecord>();
    }

    private static readonly string[] NormalSuiteIds =
    {
        "surface_forest",
        "cave_dark",
        "underworld",
        "savanna",
        "spirit_ocean",
        "cursed_coffin",
        "squirrel_workshop",
        "inventory_open",
        "proj_barrage",
        "worm_boss_cluster",
    };

    private static readonly string[] JourneySuiteIds =
    {
        "jungle_to_hell_descent",
        "surface_flight_sweep",
        "mobile_boss_arena",
        "biome_grand_tour",
    };

    private static bool _enabled;
    private static bool _hooksAttached;
    private static HarnessStage _stage = HarnessStage.Idle;
    private static readonly List<ScenarioSpec> _queue = new();
    private static readonly List<ScenarioMetrics> _results = new();
    private static readonly Dictionary<string, Point> _biomeCoords = new(StringComparer.OrdinalIgnoreCase);

    private static string _outDir = "";
    private static string _targetLabel = "unknown";
    private static string _gitCommit = "";
    private static string _worldSeed = "adamantine-bench-v1";
    private static string _worldSize = "medium";
    private static string _playerName = "AdamantineBench";
    private static string _worldName = "AdamantineBench";
    private static int _normalMeasureOverride = -1;
    private static int _normalWarmupOverride = -1;
    private static int _journeyMeasureOverride = -1;
    private static int _journeyWarmupOverride = -1;

    private static int _scenarioIdx;
    private static int _frameInStage;
    private static int _menuWaitTicks;
    private static int _projWaveCounter;
    private static Vector2[] _journeyPath = Array.Empty<Vector2>();
    private static readonly Random _rng = new(1337);

    // Frame-level measurement buffers (zero allocations during Measure)
    private static double[] _dtSamples = Array.Empty<double>();
    private static long _lastDrawTick;
    private static long _lastFrameAllocBytes;
    private static int _lastFrameGc0, _lastFrameGc1;
    private static double _lastFrameUpdMs;
    private static long _updateTicksAcc, _updateMaxTicks;
    private static long _drawTicksAcc, _drawMaxTicks;
    private static int _updateCountAcc, _drawCountAcc;
    private static int _gc0Start, _gc1Start, _gc2Start;
    private static long _allocBytesStart;
    private static double _allocMaxKbFrame;
    private static double _gcHeapStartMb, _peakRssMb;
    private static int _spikes16, _spikes20, _spikes25, _spikes33, _spikes50;
    private static readonly int[] _histogram = new int[7];
    private static double _jitterSumSq;
    private static int _jitterCount;
    private static double _prevDtMs;
    private static Process? _selfProc;

    // Entity accumulators
    private static long _npcSum, _projSum, _dustSum, _goreSum, _itemSum;
    private static int _npcMax, _projMax, _dustMax, _goreMax, _itemMax;

    // Update phase timers
    private static long _tWorldStart, _tWorldGenStart, _tPlayersStart, _tNpcsStart, _tGoresStart, _tProjsStart, _tItemsStart, _tDustsStart;
    private static PhaseAcc _pUpdWorld, _pUpdWorldGen, _pUpdPlayers, _pUpdNpcs, _pUpdGores, _pUpdProjs, _pUpdItems, _pUpdDusts;

    // Draw phase timers
    private static PhaseAcc _pLightBlur, _pLightScan, _pSceneMetrics;
    private static PhaseAcc _pRenderTiles, _pRenderTiles2, _pRenderWalls, _pRenderBg, _pRenderBlack, _pRenderWater;
    private static PhaseAcc _pDrawBlack, _pLiquidPrep;
    private static PhaseAcc _pDrawNpcs, _pDrawProjs, _pDrawDust, _pDrawGore, _pDrawItems, _pDrawUi, _pDrawMap;
    private static int _curFrameRtFlags;
    private static int _rtRebuildsTotal;

    // Timeline & top-5 spikes
    private static readonly List<SecondBucket> _timeline = new(32);
    private static SecondBucket? _curBucket;
    private static readonly SpikeRecord[] _topSpikes = new SpikeRecord[5];
    private static int _topSpikeCount;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        string? specEnv = Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_HARNESS");
        if (string.IsNullOrWhiteSpace(specEnv))
            return;

        _enabled = true;
        _stage = HarnessStage.WaitMenu;
        _results.Clear();
        _biomeCoords.Clear();
        _queue.Clear();
        _scenarioIdx = 0;
        _menuWaitTicks = 0;

        _outDir = Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_OUT")
            ?? Path.Combine(Main.SavePath, "bench-out");
        _targetLabel = Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_LABEL") ?? "unknown";
        _gitCommit = Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_COMMIT") ?? "";
        _worldSeed = Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_WORLD_SEED") ?? "adamantine-bench-v1";
        _worldSize = (Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_WORLD_SIZE") ?? "medium").Trim().ToLowerInvariant();
        _playerName = (Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_PLAYER") ?? "AdamantineBench").Trim();
        _worldName = (Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_WORLD") ?? "AdamantineBench").Trim();

        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_NORMAL_FRAMES"), out int nmf))
            _normalMeasureOverride = Math.Clamp(nmf, 30, 3600);
        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_NORMAL_WARMUP"), out int nwf))
            _normalWarmupOverride = Math.Clamp(nwf, 10, 600);
        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_JOURNEY_FRAMES"), out int jmf))
            _journeyMeasureOverride = Math.Clamp(jmf, 60, 3600);
        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_BENCH_JOURNEY_WARMUP"), out int jwf))
            _journeyWarmupOverride = Math.Clamp(jwf, 30, 600);

        BuildQueue(specEnv);

        if (!_hooksAttached)
        {
            On_Main.DoUpdate += OnDoUpdate;
            On_Main.DoDraw += OnDoDraw;
            On_LightMap.Blur += OnLightMapBlur;
            On_TileLightScanner.ExportTo += OnLightScan;
            On_SceneMetrics.ScanAndExportToMain += OnSceneMetrics;
            On_Main.RenderTiles += OnRenderTiles;
            On_Main.RenderTiles2 += OnRenderTiles2;
            On_Main.RenderWalls += OnRenderWalls;
            On_Main.RenderBackground += OnRenderBackground;
            On_Main.RenderBlack += OnRenderBlack;
            On_Main.RenderWater += OnRenderWater;
            On_Main.DrawBlack += OnDrawBlack;
            On_LiquidRenderer.PrepareDraw += OnLiquidPrep;
            On_Main.DrawNPCs += OnDrawNPCs;
            On_Main.DrawProjectiles += OnDrawProjectiles;
            On_Main.DrawDust += OnDrawDust;
            On_Main.DrawGore += OnDrawGore;
            On_Main.DrawItems += OnDrawItems;
            On_Main.DrawInterface += OnDrawInterface;
            On_Main.DrawMap += OnDrawMap;
            _hooksAttached = true;
        }

        Console.WriteLine($"[ZBenchHarness] Active target='{_targetLabel}' commit='{_gitCommit}' scenarios={_queue.Count} out='{_outDir}'");
    }

    public override void Unload()
    {
        if (_hooksAttached)
        {
            On_Main.DoUpdate -= OnDoUpdate;
            On_Main.DoDraw -= OnDoDraw;
            On_LightMap.Blur -= OnLightMapBlur;
            On_TileLightScanner.ExportTo -= OnLightScan;
            On_SceneMetrics.ScanAndExportToMain -= OnSceneMetrics;
            On_Main.RenderTiles -= OnRenderTiles;
            On_Main.RenderTiles2 -= OnRenderTiles2;
            On_Main.RenderWalls -= OnRenderWalls;
            On_Main.RenderBackground -= OnRenderBackground;
            On_Main.RenderBlack -= OnRenderBlack;
            On_Main.RenderWater -= OnRenderWater;
            On_Main.DrawBlack -= OnDrawBlack;
            On_LiquidRenderer.PrepareDraw -= OnLiquidPrep;
            On_Main.DrawNPCs -= OnDrawNPCs;
            On_Main.DrawProjectiles -= OnDrawProjectiles;
            On_Main.DrawDust -= OnDrawDust;
            On_Main.DrawGore -= OnDrawGore;
            On_Main.DrawItems -= OnDrawItems;
            On_Main.DrawInterface -= OnDrawInterface;
            On_Main.DrawMap -= OnDrawMap;
            _hooksAttached = false;
        }
        _enabled = false;
        _stage = HarnessStage.Idle;
    }

    private static Dictionary<string, ScenarioSpec> BuildCatalog()
    {
        int nW = _normalWarmupOverride > 0 ? _normalWarmupOverride : 30;
        int nM = _normalMeasureOverride > 0 ? _normalMeasureOverride : 150;
        int jW = _journeyWarmupOverride > 0 ? _journeyWarmupOverride : 90;
        int jM = _journeyMeasureOverride > 0 ? _journeyMeasureOverride : 900;

        var d = new Dictionary<string, ScenarioSpec>(StringComparer.OrdinalIgnoreCase);
        void Add(ScenarioSpec s) => d[s.Id] = s;

        // Normal static/biome/UI/combat suite (10 scenarios)
        Add(new ScenarioSpec { Id = "surface_forest", Suite = "normal", BiomeKey = "surface_forest", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "cave_dark", Suite = "normal", BiomeKey = "cave_dark", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "underworld", Suite = "normal", BiomeKey = "underworld", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "savanna", Suite = "normal", BiomeKey = "savanna", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "spirit_ocean", Suite = "normal", BiomeKey = "spirit_ocean", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "cursed_coffin", Suite = "normal", BiomeKey = "cursed_coffin", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "squirrel_workshop", Suite = "normal", BiomeKey = "squirrel_workshop", WarmupFrames = nW, MeasureFrames = nM, StaticVisualHash = true });
        Add(new ScenarioSpec { Id = "inventory_open", Suite = "normal", BiomeKey = "surface_forest", WarmupFrames = nW, MeasureFrames = nM, InventoryOpen = true });
        Add(new ScenarioSpec { Id = "proj_barrage", Suite = "normal", BiomeKey = "surface_forest", WarmupFrames = nW, MeasureFrames = nM, IsNight = true, BossCount = 3, ProjectileBarrage = true });
        Add(new ScenarioSpec { Id = "worm_boss_cluster", Suite = "normal", BiomeKey = "surface_forest", WarmupFrames = nW, MeasureFrames = nM, IsNight = true, WormCluster = true, ProjectileBarrage = true });

        // Journey long 15s continuous traversal & mobile combat suite (4 scenarios)
        Add(new ScenarioSpec { Id = "jungle_to_hell_descent", Suite = "journey", BiomeKey = "jungle", Motion = MotionProfile.DescentToHell, WarmupFrames = jW, MeasureFrames = jM });
        Add(new ScenarioSpec { Id = "surface_flight_sweep", Suite = "journey", BiomeKey = "surface_forest", Motion = MotionProfile.HorizontalFlightSweep, WarmupFrames = jW, MeasureFrames = jM });
        Add(new ScenarioSpec { Id = "mobile_boss_arena", Suite = "journey", BiomeKey = "surface_forest", Motion = MotionProfile.MobileBossArena, WarmupFrames = jW, MeasureFrames = jM, IsNight = true, Rain = true, BossCount = 3, ModpackBosses = true, ProjectileBarrage = true, ExtraDustPerTick = 40 });
        Add(new ScenarioSpec { Id = "biome_grand_tour", Suite = "journey", BiomeKey = "surface_forest", Motion = MotionProfile.BiomeGrandTour, WarmupFrames = jW, MeasureFrames = jM });

        return d;
    }

    private static void BuildQueue(string specEnv)
    {
        var catalog = BuildCatalog();
        foreach (string token in specEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string lower = token.ToLowerInvariant();
            if (lower == "normal")
            {
                foreach (string id in NormalSuiteIds) _queue.Add(catalog[id]);
            }
            else if (lower == "journey")
            {
                foreach (string id in JourneySuiteIds) _queue.Add(catalog[id]);
            }
            else if (lower == "both" || lower == "all")
            {
                foreach (string id in NormalSuiteIds) _queue.Add(catalog[id]);
                foreach (string id in JourneySuiteIds) _queue.Add(catalog[id]);
            }
            else if (catalog.TryGetValue(token, out ScenarioSpec? s))
            {
                _queue.Add(s);
            }
            else
            {
                Console.WriteLine($"[ZBenchHarness] WARN: unknown scenario/suite '{token}', skipping.");
            }
        }
        if (_queue.Count == 0)
            _queue.Add(catalog["surface_forest"]);
    }

    // --- ModSystem Update sub-phase hooks (zero MonoMod detours) ---
    public override void PreUpdateEntities() { if (_stage == HarnessStage.Measure) _tWorldStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateEverything()
    {
        if (_stage == HarnessStage.Measure && _tWorldStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tWorldStart;
            _pUpdWorld.TotalTicks += d; _pUpdWorld.CurFrameTicks += d; _pUpdWorld.Calls++;
        }
    }
    public override void PreUpdateWorld() { if (_stage == HarnessStage.Measure) _tWorldGenStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateWorld()
    {
        if (_stage == HarnessStage.Measure && _tWorldGenStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tWorldGenStart;
            _pUpdWorldGen.TotalTicks += d; _pUpdWorldGen.CurFrameTicks += d; _pUpdWorldGen.Calls++;
        }
    }
    public override void PreUpdatePlayers() { if (_stage == HarnessStage.Measure) _tPlayersStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdatePlayers()
    {
        if (_stage == HarnessStage.Measure && _tPlayersStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tPlayersStart;
            _pUpdPlayers.TotalTicks += d; _pUpdPlayers.CurFrameTicks += d; _pUpdPlayers.Calls++;
        }
    }
    public override void PreUpdateNPCs() { if (_stage == HarnessStage.Measure) _tNpcsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateNPCs()
    {
        if (_stage == HarnessStage.Measure && _tNpcsStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tNpcsStart;
            _pUpdNpcs.TotalTicks += d; _pUpdNpcs.CurFrameTicks += d; _pUpdNpcs.Calls++;
        }
    }
    public override void PreUpdateGores() { if (_stage == HarnessStage.Measure) _tGoresStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateGores()
    {
        if (_stage == HarnessStage.Measure && _tGoresStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tGoresStart;
            _pUpdGores.TotalTicks += d; _pUpdGores.CurFrameTicks += d; _pUpdGores.Calls++;
        }
    }
    public override void PreUpdateProjectiles() { if (_stage == HarnessStage.Measure) _tProjsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateProjectiles()
    {
        if (_stage == HarnessStage.Measure && _tProjsStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tProjsStart;
            _pUpdProjs.TotalTicks += d; _pUpdProjs.CurFrameTicks += d; _pUpdProjs.Calls++;
        }
    }
    public override void PreUpdateItems() { if (_stage == HarnessStage.Measure) _tItemsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateItems()
    {
        if (_stage == HarnessStage.Measure && _tItemsStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tItemsStart;
            _pUpdItems.TotalTicks += d; _pUpdItems.CurFrameTicks += d; _pUpdItems.Calls++;
        }
    }
    public override void PreUpdateDusts() { if (_stage == HarnessStage.Measure) _tDustsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateDusts()
    {
        if (_stage == HarnessStage.Measure && _tDustsStart != 0)
        {
            long d = Stopwatch.GetTimestamp() - _tDustsStart;
            _pUpdDusts.TotalTicks += d; _pUpdDusts.CurFrameTicks += d; _pUpdDusts.Calls++;
        }
    }

    // --- Once-per-frame Draw & Lighting phase hooks ---
    private static void OnLightMapBlur(On_LightMap.orig_Blur orig, LightMap self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pLightBlur.TotalTicks += d; _pLightBlur.CurFrameTicks += d; _pLightBlur.Calls++;
    }

    private static void OnLightScan(On_TileLightScanner.orig_ExportTo orig, TileLightScanner self, Rectangle area, LightMap outputMap, TileLightScannerOptions options)
    {
        if (_stage != HarnessStage.Measure) { orig(self, area, outputMap, options); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, area, outputMap, options);
        long d = Stopwatch.GetTimestamp() - t0;
        _pLightScan.TotalTicks += d; _pLightScan.CurFrameTicks += d; _pLightScan.Calls++;
    }

    private static void OnSceneMetrics(On_SceneMetrics.orig_ScanAndExportToMain orig, SceneMetrics self, SceneMetricsScanSettings settings)
    {
        if (_stage != HarnessStage.Measure) { orig(self, settings); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, settings);
        long d = Stopwatch.GetTimestamp() - t0;
        _pSceneMetrics.TotalTicks += d; _pSceneMetrics.CurFrameTicks += d; _pSceneMetrics.Calls++;
    }

    private static void OnRenderTiles(On_Main.orig_RenderTiles orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderTiles.TotalTicks += d; _pRenderTiles.CurFrameTicks += d; _pRenderTiles.Calls++;
        _curFrameRtFlags |= 1; _rtRebuildsTotal++;
    }

    private static void OnRenderTiles2(On_Main.orig_RenderTiles2 orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderTiles2.TotalTicks += d; _pRenderTiles2.CurFrameTicks += d; _pRenderTiles2.Calls++;
        _curFrameRtFlags |= 2; _rtRebuildsTotal++;
    }

    private static void OnRenderWalls(On_Main.orig_RenderWalls orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderWalls.TotalTicks += d; _pRenderWalls.CurFrameTicks += d; _pRenderWalls.Calls++;
        _curFrameRtFlags |= 4; _rtRebuildsTotal++;
    }

    private static void OnRenderBackground(On_Main.orig_RenderBackground orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderBg.TotalTicks += d; _pRenderBg.CurFrameTicks += d; _pRenderBg.Calls++;
        _curFrameRtFlags |= 8; _rtRebuildsTotal++;
    }

    private static void OnRenderBlack(On_Main.orig_RenderBlack orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderBlack.TotalTicks += d; _pRenderBlack.CurFrameTicks += d; _pRenderBlack.Calls++;
        _curFrameRtFlags |= 16; _rtRebuildsTotal++;
    }

    private static void OnRenderWater(On_Main.orig_RenderWater orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pRenderWater.TotalTicks += d; _pRenderWater.CurFrameTicks += d; _pRenderWater.Calls++;
        _curFrameRtFlags |= 32; _rtRebuildsTotal++;
    }

    private static void OnDrawBlack(On_Main.orig_DrawBlack orig, Main self, bool force)
    {
        if (_stage != HarnessStage.Measure) { orig(self, force); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, force);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawBlack.TotalTicks += d; _pDrawBlack.CurFrameTicks += d; _pDrawBlack.Calls++;
    }

    private static void OnLiquidPrep(On_LiquidRenderer.orig_PrepareDraw orig, LiquidRenderer self, Rectangle drawArea)
    {
        if (_stage != HarnessStage.Measure) { orig(self, drawArea); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, drawArea);
        long d = Stopwatch.GetTimestamp() - t0;
        _pLiquidPrep.TotalTicks += d; _pLiquidPrep.CurFrameTicks += d; _pLiquidPrep.Calls++;
    }

    private static void OnDrawNPCs(On_Main.orig_DrawNPCs orig, Main self, bool behindTiles)
    {
        if (_stage != HarnessStage.Measure) { orig(self, behindTiles); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, behindTiles);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawNpcs.TotalTicks += d; _pDrawNpcs.CurFrameTicks += d; _pDrawNpcs.Calls++;
    }

    private static void OnDrawProjectiles(On_Main.orig_DrawProjectiles orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawProjs.TotalTicks += d; _pDrawProjs.CurFrameTicks += d; _pDrawProjs.Calls++;
    }

    private static void OnDrawDust(On_Main.orig_DrawDust orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawDust.TotalTicks += d; _pDrawDust.CurFrameTicks += d; _pDrawDust.Calls++;
    }

    private static void OnDrawGore(On_Main.orig_DrawGore orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawGore.TotalTicks += d; _pDrawGore.CurFrameTicks += d; _pDrawGore.Calls++;
    }

    private static void OnDrawItems(On_Main.orig_DrawItems orig, Main self)
    {
        if (_stage != HarnessStage.Measure) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawItems.TotalTicks += d; _pDrawItems.CurFrameTicks += d; _pDrawItems.Calls++;
    }

    private static void OnDrawInterface(On_Main.orig_DrawInterface orig, Main self, GameTime gameTime)
    {
        if (_stage != HarnessStage.Measure) { orig(self, gameTime); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawUi.TotalTicks += d; _pDrawUi.CurFrameTicks += d; _pDrawUi.Calls++;
    }

    private static void OnDrawMap(On_Main.orig_DrawMap orig, Main self, GameTime gameTime)
    {
        if (_stage != HarnessStage.Measure) { orig(self, gameTime); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        long d = Stopwatch.GetTimestamp() - t0;
        _pDrawMap.TotalTicks += d; _pDrawMap.CurFrameTicks += d; _pDrawMap.Calls++;
    }

    // --- Main Update / Draw orchestration ---
    private static void OnDoUpdate(On_Main.orig_DoUpdate orig, Main self, ref GameTime gameTime)
    {
        if (!_enabled)
        {
            orig(self, ref gameTime);
            return;
        }

        switch (_stage)
        {
            case HarnessStage.WaitMenu:
                orig(self, ref gameTime);
                TickWaitMenu();
                return;

            case HarnessStage.WaitWorldGen:
                orig(self, ref gameTime);
                if (!WorldGen.generatingWorld)
                {
                    Console.WriteLine("[ZBenchHarness] World ready, entering world...");
                    Main.LoadWorlds();
                    WorldFileData? wfd = FindBenchWorld();
                    if (wfd is not null)
                    {
                        Main.ActiveWorldFileData = wfd;
                        WorldGen.playWorld();
                        _stage = HarnessStage.WaitWorldEnter;
                    }
                }
                return;

            case HarnessStage.WaitWorldEnter:
                orig(self, ref gameTime);
                if (!Main.gameMenu && Main.LocalPlayer is { active: true })
                {
                    DiscoverBiomes();
                    _scenarioIdx = 0;
                    _frameInStage = 0;
                    _stage = HarnessStage.WorldSettle;
                }
                return;

            case HarnessStage.WorldSettle:
                orig(self, ref gameTime);
                if (++_frameInStage >= 90)
                {
                    _frameInStage = 0;
                    _stage = HarnessStage.SetupScenario;
                }
                return;

            case HarnessStage.SetupScenario:
                SetupCurrentScenario();
                orig(self, ref gameTime);
                return;

            case HarnessStage.Warmup:
            case HarnessStage.Measure:
                MaintainScenarioState();
                long t0 = Stopwatch.GetTimestamp();
                orig(self, ref gameTime);
                long dt = Stopwatch.GetTimestamp() - t0;
                if (_stage == HarnessStage.Measure)
                {
                    _updateTicksAcc += dt;
                    if (dt > _updateMaxTicks) _updateMaxTicks = dt;
                    _updateCountAcc++;
                    _lastFrameUpdMs = dt * 1000.0 / Stopwatch.Frequency;
                    CommitUpdatePhases();
                }
                return;

            default:
                orig(self, ref gameTime);
                return;
        }
    }

    private static void OnDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
    {
        if (!_enabled || (_stage != HarnessStage.Warmup && _stage != HarnessStage.Measure))
        {
            orig(self, gameTime);
            return;
        }

        ScenarioSpec spec = _queue[_scenarioIdx];
        _curFrameRtFlags = 0;
        long now = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        long drawElapsed = Stopwatch.GetTimestamp() - now;

        if (_stage == HarnessStage.Warmup)
        {
            _lastDrawTick = now;
            if (++_frameInStage >= spec.WarmupFrames)
                BeginMeasurePhase(spec);
            return;
        }

        // HarnessStage.Measure
        double dtMs = _lastDrawTick != 0 ? (now - _lastDrawTick) * 1000.0 / Stopwatch.Frequency : 0.0;
        double drawMs = drawElapsed * 1000.0 / Stopwatch.Frequency;
        _lastDrawTick = now;

        if (_frameInStage < _dtSamples.Length)
            _dtSamples[_frameInStage] = dtMs;

        if (dtMs > 16.67) _spikes16++;
        if (dtMs > 20.0) _spikes20++;
        if (dtMs > 25.0) _spikes25++;
        if (dtMs > 33.33) _spikes33++;
        if (dtMs > 50.0) _spikes50++;

        int hIdx = dtMs < 8.0 ? 0 : dtMs < 12.0 ? 1 : dtMs < 16.67 ? 2 : dtMs < 20.0 ? 3 : dtMs < 25.0 ? 4 : dtMs < 33.33 ? 5 : 6;
        _histogram[hIdx]++;

        if (_frameInStage > 0)
        {
            double diff = dtMs - _prevDtMs;
            _jitterSumSq += diff * diff;
            _jitterCount++;
        }
        _prevDtMs = dtMs;

        _drawTicksAcc += drawElapsed;
        if (drawElapsed > _drawMaxTicks) _drawMaxTicks = drawElapsed;
        _drawCountAcc++;

        long curAlloc = GC.GetTotalAllocatedBytes(false);
        double frameAllocKb = Math.Max(0L, curAlloc - _lastFrameAllocBytes) / 1024.0;
        _lastFrameAllocBytes = curAlloc;
        if (frameAllocKb > _allocMaxKbFrame) _allocMaxKbFrame = frameAllocKb;

        int curGc0 = GC.CollectionCount(0);
        int curGc1 = GC.CollectionCount(1);
        int gc0Delta = curGc0 - _lastFrameGc0;
        int gc1Delta = curGc1 - _lastFrameGc1;
        _lastFrameGc0 = curGc0;
        _lastFrameGc1 = curGc1;

        // Sample entities & top draw phase for this frame
        int npcs = CountActiveNpcs();
        int projs = CountActiveProjectiles();
        int dust = CountActiveDust();
        int gore = CountActiveGore();
        int items = CountActiveItems();
        _npcSum += npcs; if (npcs > _npcMax) _npcMax = npcs;
        _projSum += projs; if (projs > _projMax) _projMax = projs;
        _dustSum += dust; if (dust > _dustMax) _dustMax = dust;
        _goreSum += gore; if (gore > _goreMax) _goreMax = gore;
        _itemSum += items; if (items > _itemMax) _itemMax = items;

        (string topPhase, double topPhaseMs) = FindFrameTopDrawPhase();

        Player? plr = Main.LocalPlayer;
        int tileX = plr is not null ? (int)(plr.Center.X / 16f) : 0;
        int tileY = plr is not null ? (int)(plr.Center.Y / 16f) : 0;
        int sec = _frameInStage / 60;

        // Per-second timeline bucket
        if (_curBucket is null || _curBucket.Second != sec)
        {
            _curBucket = new SecondBucket { Second = sec, TileX = tileX, TileY = tileY };
            _timeline.Add(_curBucket);
        }
        _curBucket.Frames++;
        _curBucket.SumDtMs += dtMs;
        if (dtMs > _curBucket.MaxDtMs)
        {
            _curBucket.MaxDtMs = dtMs;
            _curBucket.TileX = tileX;
            _curBucket.TileY = tileY;
        }
        _curBucket.SumUpdMs += _lastFrameUpdMs;
        _curBucket.SumDrawMs += drawMs;
        if (dtMs > 25.0) _curBucket.Spikes25++;
        if (dtMs > 16.67) _curBucket.Spikes16++;
        _curBucket.SumAllocKb += frameAllocKb;
        _curBucket.Gc0 += gc0Delta;
        _curBucket.Gc1 += gc1Delta;
        if (_curFrameRtFlags != 0) _curBucket.RtRebuilds += CountBits(_curFrameRtFlags);
        if (topPhaseMs > _curBucket.TopPhaseMs)
        {
            _curBucket.TopPhaseMs = topPhaseMs;
            _curBucket.TopPhase = topPhase;
        }

        // Top-5 worst spike forensics (zero alloc insertion sort into fixed 5-slot array)
        RecordTopSpike(new SpikeRecord
        {
            Frame = _frameInStage,
            Second = sec,
            DtMs = dtMs,
            UpdMs = _lastFrameUpdMs,
            DrawMs = drawMs,
            AllocKb = frameAllocKb,
            Gc0Delta = gc0Delta,
            Gc1Delta = gc1Delta,
            TileX = tileX,
            TileY = tileY,
            Npcs = npcs,
            Projs = projs,
            Dust = dust,
            RtFlags = _curFrameRtFlags,
            TopPhase = topPhase,
            TopPhaseMs = topPhaseMs,
        });

        // Sample RSS every 30 frames to track Peak RSS without syscall overhead
        if ((_frameInStage % 30) == 0)
            SamplePeakRss();

        CommitDrawPhases();

        if (++_frameInStage >= spec.MeasureFrames)
            CompleteCurrentScenario(spec);
    }

    private static (string Name, double Ms) FindFrameTopDrawPhase()
    {
        long best = 0;
        string name = "Other";
        void Check(string n, long t) { if (t > best) { best = t; name = n; } }
        // Update sub-phases from most recent tick
        Check("U:WorldGen", _pUpdWorldGen.LastFrameTicks);
        Check("U:Players", _pUpdPlayers.LastFrameTicks);
        Check("U:NPCs", _pUpdNpcs.LastFrameTicks);
        Check("U:Projs", _pUpdProjs.LastFrameTicks);
        Check("U:Dusts", _pUpdDusts.LastFrameTicks);
        Check("U:Gores", _pUpdGores.LastFrameTicks);
        Check("U:Items", _pUpdItems.LastFrameTicks);
        long uSubSum = _pUpdWorldGen.LastFrameTicks + _pUpdPlayers.LastFrameTicks + _pUpdNpcs.LastFrameTicks +
                       _pUpdProjs.LastFrameTicks + _pUpdDusts.LastFrameTicks + _pUpdGores.LastFrameTicks + _pUpdItems.LastFrameTicks;
        long uTotalTicks = (long)(_lastFrameUpdMs * Stopwatch.Frequency / 1000.0);
        if (uTotalTicks > uSubSum) Check("U:Other", uTotalTicks - uSubSum);
        // Draw sub-phases from current frame
        Check("D:RenderTiles", _pRenderTiles.CurFrameTicks);
        Check("D:RenderTiles2", _pRenderTiles2.CurFrameTicks);
        Check("D:RenderWalls", _pRenderWalls.CurFrameTicks);
        Check("D:RenderBg", _pRenderBg.CurFrameTicks);
        Check("D:RenderBlack", _pRenderBlack.CurFrameTicks);
        Check("D:RenderWater", _pRenderWater.CurFrameTicks);
        Check("D:LightBlur", _pLightBlur.CurFrameTicks);
        Check("D:LightScan", _pLightScan.CurFrameTicks);
        Check("D:SceneMetrics", _pSceneMetrics.CurFrameTicks);
        Check("D:LiquidPrep", _pLiquidPrep.CurFrameTicks);
        Check("D:DrawBlack", _pDrawBlack.CurFrameTicks);
        Check("D:DrawNPCs", _pDrawNpcs.CurFrameTicks);
        Check("D:DrawProjs", _pDrawProjs.CurFrameTicks);
        Check("D:DrawDust", _pDrawDust.CurFrameTicks);
        Check("D:DrawGore", _pDrawGore.CurFrameTicks);
        Check("D:DrawItems", _pDrawItems.CurFrameTicks);
        Check("D:DrawUI", _pDrawUi.CurFrameTicks);
        Check("D:DrawMap", _pDrawMap.CurFrameTicks);
        return (name, best * 1000.0 / Stopwatch.Frequency);
    }

    private static void CommitUpdatePhases()
    {
        _pUpdWorld.CommitFrame();
        _pUpdWorldGen.CommitFrame();
        _pUpdPlayers.CommitFrame();
        _pUpdNpcs.CommitFrame();
        _pUpdGores.CommitFrame();
        _pUpdProjs.CommitFrame();
        _pUpdItems.CommitFrame();
        _pUpdDusts.CommitFrame();
    }

    private static void CommitDrawPhases()
    {
        _pLightBlur.CommitFrame();
        _pLightScan.CommitFrame();
        _pSceneMetrics.CommitFrame();
        _pRenderTiles.CommitFrame();
        _pRenderTiles2.CommitFrame();
        _pRenderWalls.CommitFrame();
        _pRenderBg.CommitFrame();
        _pRenderBlack.CommitFrame();
        _pRenderWater.CommitFrame();
        _pDrawBlack.CommitFrame();
        _pLiquidPrep.CommitFrame();
        _pDrawNpcs.CommitFrame();
        _pDrawProjs.CommitFrame();
        _pDrawDust.CommitFrame();
        _pDrawGore.CommitFrame();
        _pDrawItems.CommitFrame();
        _pDrawUi.CommitFrame();
        _pDrawMap.CommitFrame();
    }

    private static void RecordTopSpike(in SpikeRecord rec)
    {
        if (_topSpikeCount < _topSpikes.Length)
        {
            _topSpikes[_topSpikeCount++] = rec;
        }
        else if (rec.DtMs <= _topSpikes[_topSpikes.Length - 1].DtMs)
        {
            return;
        }
        else
        {
            _topSpikes[_topSpikes.Length - 1] = rec;
        }

        // Bubble up to keep descending by DtMs
        for (int i = _topSpikeCount - 1; i > 0; i--)
        {
            if (_topSpikes[i].DtMs > _topSpikes[i - 1].DtMs)
                (_topSpikes[i], _topSpikes[i - 1]) = (_topSpikes[i - 1], _topSpikes[i]);
            else
                break;
        }
    }

    private static int CountBits(int mask)
    {
        int c = 0;
        while (mask != 0) { c += mask & 1; mask >>= 1; }
        return c;
    }

    private static void SamplePeakRss()
    {
        try
        {
            _selfProc ??= Process.GetCurrentProcess();
            _selfProc.Refresh();
            double mb = _selfProc.WorkingSet64 / (1024.0 * 1024.0);
            if (mb > _peakRssMb) _peakRssMb = mb;
        }
        catch { }
    }

    private static void TickWaitMenu()
    {
        if (!Main.gameMenu) return;
        if (++_menuWaitTicks < 30 || Main.menuMode != 0) return;

        Console.WriteLine("[ZBenchHarness] Bootstrapping disposable test player & world...");
        Main.LoadPlayers();
        PlayerFileData? pfd = FindBenchPlayer();
        if (pfd is null)
        {
            var p = new Player
            {
                name = _playerName,
                difficulty = PlayerDifficultyID.SoftCore,
                statLifeMax = 500,
                statLife = 500,
                statManaMax = 200,
                statMana = 200,
            };
            pfd = PlayerFileData.CreateAndSave(p);
            Main.LoadPlayers();
            pfd = FindBenchPlayer() ?? pfd;
        }
        Main.SelectPlayer(pfd);

        Main.LoadWorlds();
        WorldFileData? wfd = FindBenchWorld();
        if (wfd is null)
        {
            (int wx, int wy) = _worldSize switch
            {
                "large" => (8400, 2400),
                "medium" => (6400, 1800),
                _ => (4200, 1200),
            };
            Console.WriteLine($"[ZBenchHarness] Generating disposable {_worldSize} world ({wx}x{wy}, seed={_worldSeed})...");
            Main.maxTilesX = wx;
            Main.maxTilesY = wy;
            Main.worldName = _worldName;
            Main.GameMode = GameModeID.Normal;
            Main.ActiveWorldFileData = WorldFile.CreateMetadata(Main.worldName, cloudSave: false, Main.GameMode);
            Main.ActiveWorldFileData.SetSeed(_worldSeed);
            WorldGen.CreateNewWorld();
            _stage = HarnessStage.WaitWorldGen;
            return;
        }

        Console.WriteLine($"[ZBenchHarness] Reusing cached world '{wfd.Name}' ({Path.GetFileName(wfd.Path)})...");
        Main.ActiveWorldFileData = wfd;
        WorldGen.playWorld();
        _stage = HarnessStage.WaitWorldEnter;
    }

    private static PlayerFileData? FindBenchPlayer()
    {
        foreach (PlayerFileData p in Main.PlayerList)
        {
            if (p?.Player is null) continue;
            string stem = string.IsNullOrEmpty(p.Path) ? "" : Path.GetFileNameWithoutExtension(p.Path);
            if (string.Equals(p.Player.name, _playerName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stem, _playerName, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    private static WorldFileData? FindBenchWorld()
    {
        foreach (WorldFileData w in Main.WorldList)
        {
            if (w is null) continue;
            string stem = string.IsNullOrEmpty(w.Path) ? "" : Path.GetFileNameWithoutExtension(w.Path);
            if (string.Equals(w.Name, _worldName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stem, _worldName, StringComparison.OrdinalIgnoreCase))
                return w;
        }
        return null;
    }

    private static void DiscoverBiomes()
    {
        int w = Main.maxTilesX;
        int h = Main.maxTilesY;
        int surf = (int)Main.worldSurface;
        int rock = (int)Main.rockLayer;

        Point spawn = new(Main.spawnTileX, Math.Max(60, Main.spawnTileY - 3));
        _biomeCoords["surface_forest"] = spawn;
        _biomeCoords["cave_dark"] = new Point(Main.spawnTileX, Math.Clamp(rock + 90, rock + 30, h - 250));
        _biomeCoords["underworld"] = new Point(Main.spawnTileX, h - 120);
        Point? westOcean = FindOceanWaterSurface(80, 420, surf, fromRight: false);
        Point? eastOcean = FindOceanWaterSurface(w - 420, w - 80, surf, fromRight: true);
        _biomeCoords["ocean_water"] = westOcean ?? new Point(140, Math.Max(60, surf - 25));

        Point? desert = null, jungle = null;
        for (int x = 180; x < w - 180; x += 6)
        {
            int yStart = Math.Max(50, surf - 120);
            int yEnd = Math.Min(h - 200, rock + 160);
            for (int y = yStart; y < yEnd; y += 4)
            {
                Tile t = Main.tile[x, y];
                if (!t.HasTile) continue;
                ushort type = t.TileType;
                if (desert is null && y < surf + 40 && (type == TileID.Sand || type == TileID.HardenedSand) && x > 380 && x < w - 380)
                    desert = new Point(x, FindSurfaceAirY(x, y));
                else if (jungle is null && y < surf + 60 && type == TileID.JungleGrass)
                    jungle = new Point(x, FindSurfaceAirY(x, y));
            }
        }
        _biomeCoords["desert_sandstorm"] = desert ?? spawn;
        _biomeCoords["jungle"] = jungle ?? spawn;

        DiscoverModpackBiomes(w, h, surf, rock, spawn, eastOcean ?? _biomeCoords["ocean_water"]);

        ClearAirPocket(_biomeCoords["cave_dark"], 4, 3);
        ClearAirPocket(_biomeCoords["underworld"], 4, 3);
        if (_biomeCoords.TryGetValue("cursed_coffin", out Point cc))
        {
            ClearAirPocket(cc, 6, 4);
            PlaceTestTorch(cc.X - 4, cc.Y - 2);
            PlaceTestTorch(cc.X + 4, cc.Y - 2);
            PlaceTestTorch(cc.X - 4, cc.Y + 2);
            PlaceTestTorch(cc.X + 4, cc.Y + 2);
        }
    }

    private static void DiscoverModpackBiomes(int w, int h, int surf, int rock, Point spawn, Point ocean)
    {
        var savannaTiles = new HashSet<ushort>();
        var coffinTiles = new HashSet<ushort>();
        var squirrelTiles = new HashSet<ushort>();

        if (ModLoader.TryGetMod("SpiritReforged", out Mod? spirit))
        {
            for (ushort t = TileID.Count; t < TileLoader.TileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null || mt.Mod != spirit) continue;
                if (mt.Name.Contains("SavannaGrass", StringComparison.OrdinalIgnoreCase) ||
                    mt.Name.Contains("SavannaDirt", StringComparison.OrdinalIgnoreCase))
                    savannaTiles.Add(t);
            }
        }
        if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? fargo))
        {
            for (ushort t = TileID.Count; t < TileLoader.TileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null || mt.Mod != fargo) continue;
                if (mt.Name.Contains("Coffin", StringComparison.OrdinalIgnoreCase) ||
                    mt.Name.Contains("Cursed", StringComparison.OrdinalIgnoreCase))
                    coffinTiles.Add(t);
                else if (mt.Name.Contains("Squirrel", StringComparison.OrdinalIgnoreCase) ||
                         mt.Name.Contains("Workshop", StringComparison.OrdinalIgnoreCase))
                    squirrelTiles.Add(t);
            }
        }

        Point? savanna = null, coffin = null, squirrel = null;
        if (savannaTiles.Count > 0 || coffinTiles.Count > 0 || squirrelTiles.Count > 0)
        {
            for (int x = 140; x < w - 140; x += 4)
            {
                int yStart = Math.Max(40, surf - 140);
                int yEnd = Math.Min(h - 180, rock + 240);
                for (int y = yStart; y < yEnd; y += 3)
                {
                    Tile t = Main.tile[x, y];
                    if (!t.HasTile) continue;
                    ushort type = t.TileType;
                    if (savanna is null && y < surf + 80 && savannaTiles.Contains(type))
                        savanna = new Point(x, FindSurfaceAirY(x, y));
                    else if (coffin is null && coffinTiles.Contains(type))
                        coffin = new Point(x, Math.Max(60, y - 3));
                    else if (squirrel is null && squirrelTiles.Contains(type))
                        squirrel = new Point(x, FindSurfaceAirY(x, y));
                }
            }
        }

        if (squirrel is null && ModLoader.TryGetMod("Fargowiltas", out _))
        {
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC n = Main.npc[i];
                if (n is { active: true } && n.ModNPC?.Name.Contains("Squirrel", StringComparison.OrdinalIgnoreCase) == true)
                {
                    squirrel = new Point((int)(n.Center.X / 16f), Math.Max(60, (int)(n.Center.Y / 16f) - 2));
                    break;
                }
            }
        }

        _biomeCoords["savanna"] = savanna ?? spawn;
        _biomeCoords["spirit_ocean"] = ocean;
        _biomeCoords["cursed_coffin"] = coffin ?? _biomeCoords["desert_sandstorm"];
        _biomeCoords["squirrel_workshop"] = squirrel ?? spawn;
    }

    private static Point? FindOceanWaterSurface(int xStart, int xEnd, int surf, bool fromRight)
    {
        int minX = Math.Clamp(Math.Min(xStart, xEnd), 45, Main.maxTilesX - 45);
        int maxX = Math.Clamp(Math.Max(xStart, xEnd), 45, Main.maxTilesX - 45);
        int yTop = Math.Max(45, surf - 140);
        int yBot = Math.Min(Main.maxTilesY - 220, surf + 120);
        int step = fromRight ? -4 : 4;
        int start = fromRight ? maxX : minX;
        int end = fromRight ? minX : maxX;

        for (int x = start; fromRight ? x >= end : x <= end; x += step)
        {
            for (int y = yTop; y < yBot; y++)
            {
                Tile t = Main.tile[x, y];
                if (t.HasTile && Main.tileSolid[t.TileType]) break;
                if (t.LiquidAmount > 128 && t.LiquidType == LiquidID.Water)
                {
                    int depth = 0;
                    for (int dy = 1; dy <= 10 && y + dy < Main.maxTilesY - 10; dy++)
                    {
                        Tile below = Main.tile[x, y + dy];
                        if (!below.HasTile && below.LiquidAmount > 128 && below.LiquidType == LiquidID.Water) depth++;
                        else break;
                    }
                    if (depth >= 8) return new Point(x, Math.Max(55, y - 4));
                    break;
                }
            }
        }
        return null;
    }

    private static int FindSurfaceAirY(int x, int startY)
    {
        int tx = Math.Clamp(x, 25, Main.maxTilesX - 25);
        int top = Math.Max(45, Math.Min(startY, (int)Main.worldSurface) - 140);
        int bottom = Math.Clamp(Math.Max(startY + 40, (int)Main.worldSurface + 80), top + 20, Main.maxTilesY - 220);
        int openAirRun = 0;
        for (int y = top; y <= bottom; y++)
        {
            Tile t = Main.tile[tx, y];
            if (!t.HasTile && t.LiquidAmount == 0) { openAirRun++; continue; }
            if (t.HasTile && Main.tileSolid[t.TileType] && openAirRun >= 10) return Math.Max(55, y - 4);
            openAirRun = 0;
        }
        int fallbackY = Math.Clamp(startY, 60, Main.maxTilesY - 220);
        while (fallbackY > 50 && Main.tile[tx, fallbackY].HasTile) fallbackY--;
        return Math.Max(55, fallbackY - 3);
    }

    private static void PlaceTestTorch(int x, int y)
    {
        if (x <= 20 || x >= Main.maxTilesX - 20 || y <= 20 || y >= Main.maxTilesY - 20) return;
        Tile t = Main.tile[x, y];
        t.HasTile = true; t.TileType = TileID.Torches; t.TileFrameX = 0; t.TileFrameY = 0;
    }

    private static void ClearAirPocket(Point center, int rx, int ry)
    {
        for (int x = center.X - rx; x <= center.X + rx; x++)
        {
            for (int y = center.Y - ry; y <= center.Y + ry; y++)
            {
                if (x > 20 && x < Main.maxTilesX - 20 && y > 20 && y < Main.maxTilesY - 20)
                {
                    Tile t = Main.tile[x, y];
                    t.HasTile = false; t.LiquidAmount = 0;
                }
            }
        }
    }

    private static void SetupCurrentScenario()
    {
        ScenarioSpec spec = _queue[_scenarioIdx];
        Lighting.Mode = LightMode.Color;
        Main.mapFullscreen = false;
        ClearAllEntities();

        _journeyPath = BuildJourneyPath(spec);
        Point tilePos = _biomeCoords.TryGetValue(spec.BiomeKey, out Point p) ? p : _biomeCoords["surface_forest"];
        Vector2 startPos = _journeyPath.Length > 0 ? _journeyPath[0] : new Vector2(tilePos.X * 16f, tilePos.Y * 16f);

        Player plr = Main.LocalPlayer;
        plr.Teleport(startPos, -1);
        plr.velocity = Vector2.Zero;
        plr.statLife = plr.statLifeMax2;
        plr.statMana = plr.statManaMax2;
        plr.immune = true;
        plr.immuneTime = 600;
        plr.lavaImmune = true;
        plr.creativeGodMode = true;
        for (int b = 0; b < Player.MaxBuffs; b++) { plr.buffType[b] = 0; plr.buffTime[b] = 0; }

        Main.dayTime = !spec.IsNight;
        Main.time = spec.IsNight ? 16200.0 : 27000.0;
        Main.musicVolume = 0f; Main.soundVolume = 0f; Main.ambientVolume = 0f;
        Main.bloodMoon = spec.BloodMoon;
        Main.eclipse = false; Main.snowMoon = false; Main.pumpkinMoon = false;
        Main.invasionType = 0; Main.invasionSize = 0;
        Main.playerInventory = spec.InventoryOpen;
        Main.GameZoomTarget = 1.0f;

        if (spec.Rain) { Main.StartRain(); Main.maxRaining = 0.9f; Main.cloudAlpha = 0.9f; }
        else { Main.StopRain(); Main.maxRaining = 0f; Main.cloudAlpha = 0f; }

        if (spec.Sandstorm) Sandstorm.StartSandstorm();
        else Sandstorm.StopSandstorm();

        SpawnBosses(spec.BossCount, plr.Center);
        if (spec.ModpackBosses) SpawnModpackBosses(plr.Center);
        if (spec.WormCluster)
        {
            var src = Entity.GetSource_NaturalSpawn();
            NPC.NewNPC(src, (int)plr.Center.X - 240, (int)plr.Center.Y - 120, NPCID.TheDestroyer);
            NPC.NewNPC(src, (int)plr.Center.X + 240, (int)plr.Center.Y - 120, NPCID.TheDestroyer);
            NPC.NewNPC(src, (int)plr.Center.X, (int)plr.Center.Y - 220, NPCID.EaterofWorldsHead);
        }

        _projWaveCounter = 0;
        _frameInStage = 0;
        _lastDrawTick = 0;
        _stage = HarnessStage.Warmup;

        Console.WriteLine($"[ZBenchHarness] [{_scenarioIdx + 1}/{_queue.Count}] ({spec.Suite}) {spec.Id} | target={_targetLabel} (warmup={spec.WarmupFrames}f, measure={spec.MeasureFrames}f)...");
    }

    private static void MaintainScenarioState()
    {
        ScenarioSpec spec = _queue[_scenarioIdx];
        Player plr = Main.LocalPlayer;
        if (plr is null || !plr.active) return;

        plr.creativeGodMode = true;
        plr.statLife = plr.statLifeMax2;
        plr.immune = true;
        plr.immuneTime = 60;
        plr.lavaImmune = true;
        plr.velocity = Vector2.Zero;

        if (spec.Motion != MotionProfile.None)
        {
            plr.position = EvaluateMotionPosition(spec);
        }
        else
        {
            Point tilePos = _biomeCoords.TryGetValue(spec.BiomeKey, out Point p) ? p : _biomeCoords["surface_forest"];
            plr.position = new Vector2(tilePos.X * 16f, tilePos.Y * 16f);
        }

        Main.dayTime = !spec.IsNight;
        Main.time = spec.IsNight ? 16200.0 : 27000.0;
        Main.musicVolume = 0f; Main.soundVolume = 0f; Main.ambientVolume = 0f;
        Main.playerInventory = spec.InventoryOpen;

        if (spec.Motion == MotionProfile.MobileBossArena && (_projWaveCounter % 20 == 0))
        {
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC n = Main.npc[i];
                if (n is { active: true, boss: true } && n.life < n.lifeMax * 3 / 4)
                    n.life = n.lifeMax;
            }
        }

        if (spec.ExtraDustPerTick > 0)
        {
            for (int i = 0; i < spec.ExtraDustPerTick; i++)
            {
                Vector2 pos = plr.Center + new Vector2(_rng.Next(-900, 900), _rng.Next(-500, 500));
                int d = Dust.NewDust(pos, 4, 4, DustID.Blood, _rng.Next(-3, 4), _rng.Next(-3, 4));
                if ((uint)d < (uint)Main.dust.Length) Main.dust[d].noGravity = true;
            }
        }

        if (spec.ProjectileBarrage && (_projWaveCounter % 4 == 0))
        {
            int activeProjs = CountActiveProjectiles();
            if (activeProjs < 420)
            {
                int toSpawn = Math.Min(48, 420 - activeProjs);
                var src = Entity.GetSource_NaturalSpawn();
                for (int i = 0; i < toSpawn; i++)
                {
                    float ang = (float)(i * (2.0 * Math.PI / toSpawn) + _projWaveCounter * 0.13);
                    Vector2 vel = new(MathF.Cos(ang) * 9f, MathF.Sin(ang) * 9f);
                    int pType = (i & 3) switch
                    {
                        0 => ProjectileID.WoodenArrowFriendly,
                        1 => ProjectileID.AmethystBolt,
                        2 => ProjectileID.RubyBolt,
                        _ => ProjectileID.EyeLaser,
                    };
                    int idx = Projectile.NewProjectile(src, plr.Center + vel * 4f, vel, pType, 20, 0f, plr.whoAmI);
                    if ((uint)idx < (uint)Main.projectile.Length) Main.projectile[idx].timeLeft = 180;
                }
            }
        }

        _projWaveCounter++;
    }

    private static void BeginMeasurePhase(ScenarioSpec spec)
    {
        _stage = HarnessStage.Measure;
        _frameInStage = 0;
        if (_dtSamples.Length != spec.MeasureFrames)
            _dtSamples = new double[spec.MeasureFrames];

        _updateTicksAcc = _updateMaxTicks = 0;
        _drawTicksAcc = _drawMaxTicks = 0;
        _updateCountAcc = _drawCountAcc = 0;
        _spikes16 = _spikes20 = _spikes25 = _spikes33 = _spikes50 = 0;
        Array.Clear(_histogram);
        _jitterSumSq = 0; _jitterCount = 0; _prevDtMs = 0;

        _gc0Start = GC.CollectionCount(0);
        _gc1Start = GC.CollectionCount(1);
        _gc2Start = GC.CollectionCount(2);
        _allocBytesStart = GC.GetTotalAllocatedBytes(false);
        _lastFrameAllocBytes = _allocBytesStart;
        _lastFrameGc0 = _gc0Start;
        _lastFrameGc1 = _gc1Start;
        _allocMaxKbFrame = 0;
        _gcHeapStartMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        _peakRssMb = 0;
        SamplePeakRss();

        _npcSum = _projSum = _dustSum = _goreSum = _itemSum = 0;
        _npcMax = _projMax = _dustMax = _goreMax = _itemMax = 0;

        _pUpdWorld.ResetAll(); _pUpdWorldGen.ResetAll(); _pUpdPlayers.ResetAll();
        _pUpdNpcs.ResetAll(); _pUpdGores.ResetAll(); _pUpdProjs.ResetAll();
        _pUpdItems.ResetAll(); _pUpdDusts.ResetAll();

        _pLightBlur.ResetAll(); _pLightScan.ResetAll(); _pSceneMetrics.ResetAll();
        _pRenderTiles.ResetAll(); _pRenderTiles2.ResetAll(); _pRenderWalls.ResetAll();
        _pRenderBg.ResetAll(); _pRenderBlack.ResetAll(); _pRenderWater.ResetAll();
        _pDrawBlack.ResetAll(); _pLiquidPrep.ResetAll();
        _pDrawNpcs.ResetAll(); _pDrawProjs.ResetAll(); _pDrawDust.ResetAll();
        _pDrawGore.ResetAll(); _pDrawItems.ResetAll(); _pDrawUi.ResetAll(); _pDrawMap.ResetAll();
        _rtRebuildsTotal = 0;

        _timeline.Clear();
        _curBucket = null;
        _topSpikeCount = 0;
        Array.Clear(_topSpikes);
    }

    private static void CompleteCurrentScenario(ScenarioSpec spec)
    {
        int n = spec.MeasureFrames;
        double[] sorted = new double[n];
        Array.Copy(_dtSamples, sorted, n);
        Array.Sort(sorted);

        double sum = 0;
        for (int i = 0; i < n; i++) sum += sorted[i];
        double avgDt = sum / n;

        // 1% low & 0.1% low FPS (average of worst 1% / 0.1% frames)
        int low1Count = Math.Max(1, n / 100);
        int low01Count = Math.Max(1, n / 1000);
        double low1Sum = 0, low01Sum = 0;
        for (int i = n - low1Count; i < n; i++) low1Sum += sorted[i];
        for (int i = n - low01Count; i < n; i++) low01Sum += sorted[i];
        double low1Ms = low1Sum / low1Count;
        double low01Ms = low01Sum / low01Count;

        double avgUpd = _updateCountAcc > 0 ? _updateTicksAcc * 1000.0 / (Stopwatch.Frequency * (double)_updateCountAcc) : 0.0;
        double maxUpd = _updateMaxTicks * 1000.0 / Stopwatch.Frequency;
        double avgDraw = _drawCountAcc > 0 ? _drawTicksAcc * 1000.0 / (Stopwatch.Frequency * (double)_drawCountAcc) : 0.0;
        double maxDraw = _drawMaxTicks * 1000.0 / Stopwatch.Frequency;
        long allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocBytesStart);

        SamplePeakRss();
        double curRssMb = 0;
        try { _selfProc?.Refresh(); if (_selfProc is not null) curRssMb = _selfProc.WorkingSet64 / (1024.0 * 1024.0); } catch { }

        int ticks = Math.Max(1, _updateCountAcc);
        int frames = Math.Max(1, _drawCountAcc);

        double uWorld = _pUpdWorld.AvgMs(ticks);
        double uWorldGen = _pUpdWorldGen.AvgMs(ticks);
        double uPlayers = _pUpdPlayers.AvgMs(ticks);
        double uNpcs = _pUpdNpcs.AvgMs(ticks);
        double uGores = _pUpdGores.AvgMs(ticks);
        double uProjs = _pUpdProjs.AvgMs(ticks);
        double uItems = _pUpdItems.AvgMs(ticks);
        double uDusts = _pUpdDusts.AvgMs(ticks);
        double uSubSum = uWorldGen + uPlayers + uNpcs + uGores + uProjs + uItems + uDusts;

        double dLightBlur = _pLightBlur.AvgMs(frames);
        double dLightScan = _pLightScan.AvgMs(frames);
        double dMetrics = _pSceneMetrics.AvgMs(frames);
        double dRTiles = _pRenderTiles.AvgMs(frames);
        double dRTiles2 = _pRenderTiles2.AvgMs(frames);
        double dRWalls = _pRenderWalls.AvgMs(frames);
        double dRBg = _pRenderBg.AvgMs(frames);
        double dRBlack = _pRenderBlack.AvgMs(frames);
        double dRWater = _pRenderWater.AvgMs(frames);
        double dNpcs = _pDrawNpcs.AvgMs(frames);
        double dProjs = _pDrawProjs.AvgMs(frames);
        double dDust = _pDrawDust.AvgMs(frames);
        double dGore = _pDrawGore.AvgMs(frames);
        double dItems = _pDrawItems.AvgMs(frames);
        double dUi = _pDrawUi.AvgMs(frames);
        double dMap = _pDrawMap.AvgMs(frames);
        // Non-nested top-level draw sum (DrawBlack is inside RenderBlack, LiquidPrep inside RenderWater)
        double dTopSum = dLightBlur + dLightScan + dMetrics + dRTiles + dRTiles2 + dRWalls + dRBg + dRBlack + dRWater + dNpcs + dProjs + dDust + dGore + dItems + dUi + dMap;

        ulong visHash = spec.StaticVisualHash ? ComputeBackbufferHash() : 0UL;

        var m = new ScenarioMetrics
        {
            Id = spec.Id,
            Suite = spec.Suite,
            WarmupFrames = spec.WarmupFrames,
            MeasureFrames = spec.MeasureFrames,
            TicksMeasured = _updateCountAcc,
            AvgDtMs = avgDt,
            Fps = avgDt > 0 ? 1000.0 / avgDt : 0,
            P50Ms = sorted[n / 2],
            P90Ms = sorted[(int)(n * 0.90)],
            P95Ms = sorted[(int)(n * 0.95)],
            P99Ms = sorted[(int)(n * 0.99)],
            P999Ms = sorted[Math.Min(n - 1, (int)(n * 0.999))],
            MaxDtMs = sorted[^1],
            Fps1Low = low1Ms > 0 ? 1000.0 / low1Ms : 0,
            Fps01Low = low01Ms > 0 ? 1000.0 / low01Ms : 0,
            JitterMs = _jitterCount > 0 ? Math.Sqrt(_jitterSumSq / _jitterCount) : 0,
            Spikes16 = _spikes16, Spikes20 = _spikes20, Spikes25 = _spikes25, Spikes33 = _spikes33, Spikes50 = _spikes50,
            Histogram = (int[])_histogram.Clone(),
            AvgUpdateMs = avgUpd, MaxUpdateMs = maxUpd,
            AvgDrawMs = avgDraw, MaxDrawMs = maxDraw,
            AvgWorkMs = avgUpd + avgDraw,

            UpdWorldAvg = uWorld, UpdWorldMax = _pUpdWorld.MaxMs(),
            UpdWorldGenAvg = uWorldGen, UpdWorldGenMax = _pUpdWorldGen.MaxMs(),
            UpdPlayersAvg = uPlayers, UpdPlayersMax = _pUpdPlayers.MaxMs(),
            UpdNpcsAvg = uNpcs, UpdNpcsMax = _pUpdNpcs.MaxMs(),
            UpdGoresAvg = uGores, UpdGoresMax = _pUpdGores.MaxMs(),
            UpdProjsAvg = uProjs, UpdProjsMax = _pUpdProjs.MaxMs(),
            UpdItemsAvg = uItems, UpdItemsMax = _pUpdItems.MaxMs(),
            UpdDustsAvg = uDusts, UpdDustsMax = _pUpdDusts.MaxMs(),
            UpdOtherAvg = Math.Max(0.0, avgUpd - uSubSum),

            LightBlurAvg = dLightBlur, LightBlurMax = _pLightBlur.MaxMs(), LightBlurCalls = _pLightBlur.Calls,
            LightScanAvg = dLightScan, LightScanMax = _pLightScan.MaxMs(), LightScanCalls = _pLightScan.Calls,
            SceneMetricsAvg = dMetrics, SceneMetricsMax = _pSceneMetrics.MaxMs(), SceneMetricsCalls = _pSceneMetrics.Calls,
            RenderTilesAvg = dRTiles, RenderTilesMax = _pRenderTiles.MaxMs(), RenderTilesCalls = _pRenderTiles.Calls,
            RenderTiles2Avg = dRTiles2, RenderTiles2Max = _pRenderTiles2.MaxMs(), RenderTiles2Calls = _pRenderTiles2.Calls,
            RenderWallsAvg = dRWalls, RenderWallsMax = _pRenderWalls.MaxMs(), RenderWallsCalls = _pRenderWalls.Calls,
            RenderBgAvg = dRBg, RenderBgMax = _pRenderBg.MaxMs(), RenderBgCalls = _pRenderBg.Calls,
            RenderBlackAvg = dRBlack, RenderBlackMax = _pRenderBlack.MaxMs(), RenderBlackCalls = _pRenderBlack.Calls,
            RenderWaterAvg = dRWater, RenderWaterMax = _pRenderWater.MaxMs(), RenderWaterCalls = _pRenderWater.Calls,
            DrawBlackAvg = _pDrawBlack.AvgMs(frames), DrawBlackMax = _pDrawBlack.MaxMs(), DrawBlackCalls = _pDrawBlack.Calls,
            LiquidPrepAvg = _pLiquidPrep.AvgMs(frames), LiquidPrepMax = _pLiquidPrep.MaxMs(), LiquidPrepCalls = _pLiquidPrep.Calls,
            DrawNpcsAvg = dNpcs, DrawNpcsMax = _pDrawNpcs.MaxMs(),
            DrawProjsAvg = dProjs, DrawProjsMax = _pDrawProjs.MaxMs(),
            DrawDustAvg = dDust, DrawDustMax = _pDrawDust.MaxMs(),
            DrawGoreAvg = dGore, DrawGoreMax = _pDrawGore.MaxMs(),
            DrawItemsAvg = dItems, DrawItemsMax = _pDrawItems.MaxMs(),
            DrawUiAvg = dUi, DrawUiMax = _pDrawUi.MaxMs(),
            DrawMapAvg = dMap, DrawMapMax = _pDrawMap.MaxMs(),
            DrawOtherAvg = Math.Max(0.0, avgDraw - dTopSum),
            RtRebuildsTotal = _rtRebuildsTotal,

            AllocKbPerFrame = allocDelta / (1024.0 * frames),
            AllocMaxKbFrame = _allocMaxKbFrame,
            Gc0 = GC.CollectionCount(0) - _gc0Start,
            Gc1 = GC.CollectionCount(1) - _gc1Start,
            Gc2 = GC.CollectionCount(2) - _gc2Start,
            GcHeapStartMb = _gcHeapStartMb,
            GcHeapEndMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0),
            RssMb = curRssMb,
            PeakRssMb = _peakRssMb,
            AvgNpcs = _npcSum / (double)frames, MaxNpcs = _npcMax,
            AvgProjs = _projSum / (double)frames, MaxProjs = _projMax,
            AvgDust = _dustSum / (double)frames, MaxDust = _dustMax,
            AvgGore = _goreSum / (double)frames, MaxGore = _goreMax,
            AvgItems = _itemSum / (double)frames, MaxItems = _itemMax,
            VisualHash = visHash,
            Timeline = new List<SecondBucket>(_timeline),
            TopSpikes = _topSpikes.Take(_topSpikeCount).ToArray(),
        };

        _results.Add(m);
        Console.WriteLine(
            $"  => [{m.Suite}] {m.Id,-22} | work={m.AvgWorkMs:F2}ms (upd={m.AvgUpdateMs:F2} draw={m.AvgDrawMs:F2}) | " +
            $"FPS={m.Fps:F1} (1%={m.Fps1Low:F1} P99={m.P99Ms:F1}ms max={m.MaxDtMs:F1}ms) | " +
            $"spk(>16/>25/>33)={m.Spikes16}/{m.Spikes25}/{m.Spikes33} | alloc={m.AllocKbPerFrame:F1}KB/f gc={m.Gc0}/{m.Gc1}/{m.Gc2} | " +
            $"RT={m.RtRebuildsTotal} blur={m.LightBlurAvg:F2}ms scan={m.LightScanAvg:F2}ms rTiles={m.RenderTilesAvg:F2}ms UI={m.DrawUiAvg:F2}ms");

        _scenarioIdx++;
        if (_scenarioIdx < _queue.Count)
            _stage = HarnessStage.SetupScenario;
        else
            FinishAll();
    }

    private static ulong ComputeBackbufferHash()
    {
        try
        {
            GraphicsDevice? gd = Main.graphics?.GraphicsDevice;
            if (gd is null) return 0UL;
            int w = gd.PresentationParameters.BackBufferWidth;
            int h = gd.PresentationParameters.BackBufferHeight;
            if (w <= 0 || h <= 0) return 0UL;
            var buf = new Color[w * h];
            gd.GetBackBufferData(buf);
            ulong hash = 14695981039346656037UL;
            // Stride 4 pixels for fast deterministic visual fingerprint
            for (int i = 0; i < buf.Length; i += 4)
            {
                hash ^= buf[i].PackedValue;
                hash *= 1099511628211UL;
            }
            return hash;
        }
        catch { return 0UL; }
    }

    private static void FinishAll()
    {
        _stage = HarnessStage.Done;
        Directory.CreateDirectory(_outDir);

        string jsonPath = Path.Combine(_outDir, "bench-report.json");
        string csvPath = Path.Combine(_outDir, "bench-report.csv");

        bool admInstalled = ModLoader.TryGetMod("Adamantine", out Mod? admMod);
        string admVer = admInstalled && admMod is not null ? admMod.Version.ToString() : "NONE";
        string tmlVer = BuildInfo.tMLVersion?.ToString() ?? "unknown";
        string tmlBranch = BuildInfo.BranchName ?? "unknown";
        string terrariaVer = Main.versionNumber ?? "unknown";
        string gpu = "";
        try { gpu = Main.graphics?.GraphicsDevice?.Adapter?.Description ?? ""; } catch { }

        var mods = ModLoader.Mods
            .Where(m => m.Name != "ModLoader" && m.Name != "ZBenchHarness")
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => $"{m.Name}@{m.Version}")
            .ToList();

        string epochId = $"terraria-{terrariaVer}_tml-{tmlVer}";

        // Write CSV
        var csv = new StringBuilder();
        csv.AppendLine("target,suite,scenario,work_ms,upd_ms,draw_ms,fps,fps_1low,fps_01low,p50_ms,p90_ms,p95_ms,p99_ms,p999_ms,max_ms,jitter_ms,spk16,spk20,spk25,spk33,spk50,alloc_kbf,alloc_max_kb,gc0,gc1,gc2,rss_mb,peak_rss_mb,rt_rebuilds,u_worldgen,u_players,u_npcs,u_projs,u_dust,u_gore,u_items,u_other,d_blur,d_scan,d_metrics,d_rtiles,d_rtiles2,d_rwalls,d_rbg,d_rblack,d_rwater,d_drawblack,d_liqprep,d_npcs,d_projs,d_dust,d_gore,d_items,d_ui,d_map,d_other,avg_npcs,avg_projs,avg_dust,vis_hash");
        foreach (ScenarioMetrics m in _results)
        {
            csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2},{3:F3},{4:F3},{5:F3},{6:F2},{7:F2},{8:F2},{9:F3},{10:F3},{11:F3},{12:F3},{13:F3},{14:F3},{15:F3},{16},{17},{18},{19},{20},{21:F2},{22:F1},{23},{24},{25},{26:F1},{27:F1},{28},{29:F3},{30:F3},{31:F3},{32:F3},{33:F3},{34:F3},{35:F3},{36:F3},{37:F3},{38:F3},{39:F3},{40:F3},{41:F3},{42:F3},{43:F3},{44:F3},{45:F3},{46:F3},{47:F3},{48:F3},{49:F3},{50:F3},{51:F3},{52:F3},{53:F3},{54:F3},{55:F3},{56:F1},{57:F1},{58:F1},{59:X16}",
                _targetLabel, m.Suite, m.Id,
                m.AvgWorkMs, m.AvgUpdateMs, m.AvgDrawMs, m.Fps, m.Fps1Low, m.Fps01Low,
                m.P50Ms, m.P90Ms, m.P95Ms, m.P99Ms, m.P999Ms, m.MaxDtMs, m.JitterMs,
                m.Spikes16, m.Spikes20, m.Spikes25, m.Spikes33, m.Spikes50,
                m.AllocKbPerFrame, m.AllocMaxKbFrame, m.Gc0, m.Gc1, m.Gc2, m.RssMb, m.PeakRssMb, m.RtRebuildsTotal,
                m.UpdWorldGenAvg, m.UpdPlayersAvg, m.UpdNpcsAvg, m.UpdProjsAvg, m.UpdDustsAvg, m.UpdGoresAvg, m.UpdItemsAvg, m.UpdOtherAvg,
                m.LightBlurAvg, m.LightScanAvg, m.SceneMetricsAvg,
                m.RenderTilesAvg, m.RenderTiles2Avg, m.RenderWallsAvg, m.RenderBgAvg, m.RenderBlackAvg, m.RenderWaterAvg,
                m.DrawBlackAvg, m.LiquidPrepAvg, m.DrawNpcsAvg, m.DrawProjsAvg, m.DrawDustAvg, m.DrawGoreAvg, m.DrawItemsAvg, m.DrawUiAvg, m.DrawMapAvg, m.DrawOtherAvg,
                m.AvgNpcs, m.AvgProjs, m.AvgDust, m.VisualHash));
        }
        File.WriteAllText(csvPath, csv.ToString());

        // Write structured JSON (schema v3)
        var j = new StringBuilder(65536);
        j.AppendLine("{");
        j.AppendLine("  \"schemaVersion\": 3,");
        j.AppendLine($"  \"timestamp\": \"{DateTime.Now:O}\",");
        j.AppendLine($"  \"epochId\": \"{Esc(epochId)}\",");
        j.AppendLine("  \"environment\": {");
        j.AppendLine($"    \"terrariaVersion\": \"{Esc(terrariaVer)}\",");
        j.AppendLine($"    \"terrariaRelease\": {Main.curRelease},");
        j.AppendLine($"    \"tModLoaderVersion\": \"{Esc(tmlVer)}\",");
        j.AppendLine($"    \"tModLoaderBranch\": \"{Esc(tmlBranch)}\",");
        j.AppendLine($"    \"dotnet\": \"{Esc(RuntimeInformation.FrameworkDescription)}\",");
        j.AppendLine($"    \"os\": \"{Esc(RuntimeInformation.OSDescription)}\",");
        j.AppendLine($"    \"gpu\": \"{Esc(gpu)}\",");
        j.AppendLine($"    \"resolution\": \"{Main.screenWidth}x{Main.screenHeight}\",");
        j.AppendLine($"    \"worldSize\": \"{Esc(_worldSize)}\",");
        j.AppendLine($"    \"worldSeed\": \"{Esc(_worldSeed)}\",");
        j.AppendLine($"    \"modCount\": {mods.Count},");
        j.AppendLine($"    \"mods\": [{string.Join(", ", mods.Select(x => $"\"{Esc(x)}\""))}]");
        j.AppendLine("  },");
        j.AppendLine("  \"target\": {");
        j.AppendLine($"    \"label\": \"{Esc(_targetLabel)}\",");
        j.AppendLine($"    \"adamantineInstalled\": {(admInstalled ? "true" : "false")},");
        j.AppendLine($"    \"adamantineVersion\": \"{Esc(admVer)}\",");
        j.AppendLine($"    \"gitCommit\": \"{Esc(_gitCommit)}\"");
        j.AppendLine("  },");
        j.AppendLine("  \"scenarios\": [");

        for (int i = 0; i < _results.Count; i++)
        {
            ScenarioMetrics m = _results[i];
            j.AppendLine("    {");
            j.AppendLine($"      \"id\": \"{Esc(m.Id)}\", \"suite\": \"{Esc(m.Suite)}\", \"warmupFrames\": {m.WarmupFrames}, \"measureFrames\": {m.MeasureFrames}, \"ticks\": {m.TicksMeasured},");
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"frametime\": {{ \"avgMs\": {0:F3}, \"fps\": {1:F2}, \"fps1Low\": {2:F2}, \"fps01Low\": {3:F2}, \"p50Ms\": {4:F3}, \"p90Ms\": {5:F3}, \"p95Ms\": {6:F3}, \"p99Ms\": {7:F3}, \"p999Ms\": {8:F3}, \"maxMs\": {9:F3}, \"jitterMs\": {10:F3}, \"spikes16\": {11}, \"spikes20\": {12}, \"spikes25\": {13}, \"spikes33\": {14}, \"spikes50\": {15}, \"histogram\": [{16},{17},{18},{19},{20},{21},{22}] }},",
                m.AvgDtMs, m.Fps, m.Fps1Low, m.Fps01Low, m.P50Ms, m.P90Ms, m.P95Ms, m.P99Ms, m.P999Ms, m.MaxDtMs, m.JitterMs,
                m.Spikes16, m.Spikes20, m.Spikes25, m.Spikes33, m.Spikes50,
                m.Histogram[0], m.Histogram[1], m.Histogram[2], m.Histogram[3], m.Histogram[4], m.Histogram[5], m.Histogram[6]));
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"work\": {{ \"totalMs\": {0:F3}, \"updAvgMs\": {1:F3}, \"updMaxMs\": {2:F3}, \"drawAvgMs\": {3:F3}, \"drawMaxMs\": {4:F3} }},",
                m.AvgWorkMs, m.AvgUpdateMs, m.MaxUpdateMs, m.AvgDrawMs, m.MaxDrawMs));
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"updatePhases\": {{ \"world\": [{0:F3},{1:F3}], \"worldGen\": [{2:F3},{3:F3}], \"players\": [{4:F3},{5:F3}], \"npcs\": [{6:F3},{7:F3}], \"gores\": [{8:F3},{9:F3}], \"projs\": [{10:F3},{11:F3}], \"items\": [{12:F3},{13:F3}], \"dusts\": [{14:F3},{15:F3}], \"other\": {16:F3} }},",
                m.UpdWorldAvg, m.UpdWorldMax, m.UpdWorldGenAvg, m.UpdWorldGenMax,
                m.UpdPlayersAvg, m.UpdPlayersMax, m.UpdNpcsAvg, m.UpdNpcsMax,
                m.UpdGoresAvg, m.UpdGoresMax, m.UpdProjsAvg, m.UpdProjsMax,
                m.UpdItemsAvg, m.UpdItemsMax, m.UpdDustsAvg, m.UpdDustsMax, m.UpdOtherAvg));
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"drawPhases\": {{ \"lightBlur\": [{0:F3},{1:F3},{2}], \"lightScan\": [{3:F3},{4:F3},{5}], \"sceneMetrics\": [{6:F3},{7:F3},{8}], \"renderTiles\": [{9:F3},{10:F3},{11}], \"renderTiles2\": [{12:F3},{13:F3},{14}], \"renderWalls\": [{15:F3},{16:F3},{17}], \"renderBg\": [{18:F3},{19:F3},{20}], \"renderBlack\": [{21:F3},{22:F3},{23}], \"renderWater\": [{24:F3},{25:F3},{26}], \"drawBlack\": [{27:F3},{28:F3},{29}], \"liquidPrep\": [{30:F3},{31:F3},{32}], \"drawNpcs\": [{33:F3},{34:F3}], \"drawProjs\": [{35:F3},{36:F3}], \"drawDust\": [{37:F3},{38:F3}], \"drawGore\": [{39:F3},{40:F3}], \"drawItems\": [{41:F3},{42:F3}], \"drawUi\": [{43:F3},{44:F3}], \"drawMap\": [{45:F3},{46:F3}], \"other\": {47:F3}, \"rtRebuilds\": {48} }},",
                m.LightBlurAvg, m.LightBlurMax, m.LightBlurCalls,
                m.LightScanAvg, m.LightScanMax, m.LightScanCalls,
                m.SceneMetricsAvg, m.SceneMetricsMax, m.SceneMetricsCalls,
                m.RenderTilesAvg, m.RenderTilesMax, m.RenderTilesCalls,
                m.RenderTiles2Avg, m.RenderTiles2Max, m.RenderTiles2Calls,
                m.RenderWallsAvg, m.RenderWallsMax, m.RenderWallsCalls,
                m.RenderBgAvg, m.RenderBgMax, m.RenderBgCalls,
                m.RenderBlackAvg, m.RenderBlackMax, m.RenderBlackCalls,
                m.RenderWaterAvg, m.RenderWaterMax, m.RenderWaterCalls,
                m.DrawBlackAvg, m.DrawBlackMax, m.DrawBlackCalls,
                m.LiquidPrepAvg, m.LiquidPrepMax, m.LiquidPrepCalls,
                m.DrawNpcsAvg, m.DrawNpcsMax, m.DrawProjsAvg, m.DrawProjsMax,
                m.DrawDustAvg, m.DrawDustMax, m.DrawGoreAvg, m.DrawGoreMax,
                m.DrawItemsAvg, m.DrawItemsMax, m.DrawUiAvg, m.DrawUiMax,
                m.DrawMapAvg, m.DrawMapMax, m.DrawOtherAvg, m.RtRebuildsTotal));
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"memory\": {{ \"allocKbF\": {0:F2}, \"allocMaxKb\": {1:F1}, \"gc0\": {2}, \"gc1\": {3}, \"gc2\": {4}, \"heapStartMb\": {5:F1}, \"heapEndMb\": {6:F1}, \"rssMb\": {7:F1}, \"peakRssMb\": {8:F1} }},",
                m.AllocKbPerFrame, m.AllocMaxKbFrame, m.Gc0, m.Gc1, m.Gc2, m.GcHeapStartMb, m.GcHeapEndMb, m.RssMb, m.PeakRssMb));
            j.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "      \"entities\": {{ \"avgNpcs\": {0:F1}, \"maxNpcs\": {1}, \"avgProjs\": {2:F1}, \"maxProjs\": {3}, \"avgDust\": {4:F1}, \"maxDust\": {5}, \"avgGore\": {6:F1}, \"maxGore\": {7}, \"avgItems\": {8:F1}, \"maxItems\": {9} }},",
                m.AvgNpcs, m.MaxNpcs, m.AvgProjs, m.MaxProjs, m.AvgDust, m.MaxDust, m.AvgGore, m.MaxGore, m.AvgItems, m.MaxItems));
            j.AppendLine($"      \"visualHash\": \"{m.VisualHash:X16}\",");

            // Top spikes
            j.Append("      \"topSpikes\": [");
            for (int s = 0; s < m.TopSpikes.Length; s++)
            {
                SpikeRecord r = m.TopSpikes[s];
                if (s > 0) j.Append(", ");
                j.Append(string.Format(CultureInfo.InvariantCulture,
                    "{{ \"f\": {0}, \"sec\": {1}, \"dt\": {2:F2}, \"upd\": {3:F2}, \"draw\": {4:F2}, \"allocKb\": {5:F1}, \"gc0\": {6}, \"gc1\": {7}, \"x\": {8}, \"y\": {9}, \"rt\": {10}, \"top\": \"{11}\", \"topMs\": {12:F2} }}",
                    r.Frame, r.Second, r.DtMs, r.UpdMs, r.DrawMs, r.AllocKb, r.Gc0Delta, r.Gc1Delta, r.TileX, r.TileY, r.RtFlags, Esc(r.TopPhase), r.TopPhaseMs));
            }
            j.AppendLine("],");

            // Timeline buckets
            j.Append("      \"timeline\": [");
            for (int b = 0; b < m.Timeline.Count; b++)
            {
                SecondBucket bk = m.Timeline[b];
                if (b > 0) j.Append(", ");
                int bf = Math.Max(1, bk.Frames);
                j.Append(string.Format(CultureInfo.InvariantCulture,
                    "{{ \"s\": {0}, \"dt\": {1:F2}, \"max\": {2:F2}, \"upd\": {3:F2}, \"draw\": {4:F2}, \"spk25\": {5}, \"spk16\": {6}, \"alloc\": {7:F1}, \"gc0\": {8}, \"gc1\": {9}, \"x\": {10}, \"y\": {11}, \"rt\": {12}, \"top\": \"{13}\", \"topMs\": {14:F2} }}",
                    bk.Second, bk.SumDtMs / bf, bk.MaxDtMs, bk.SumUpdMs / bf, bk.SumDrawMs / bf, bk.Spikes25, bk.Spikes16, bk.SumAllocKb / bf, bk.Gc0, bk.Gc1, bk.TileX, bk.TileY, bk.RtRebuilds, Esc(bk.TopPhase), bk.TopPhaseMs));
            }
            j.AppendLine("]");
            j.AppendLine(i + 1 < _results.Count ? "    }," : "    }");
        }

        j.AppendLine("  ]");
        j.AppendLine("}");
        File.WriteAllText(jsonPath, j.ToString());

        Console.WriteLine($"[ZBenchHarness] COMPLETE target='{_targetLabel}' -> {jsonPath} & {csvPath}");

        // Cleanly shut down Adamantine EngineHost via reflection if Adamantine is loaded
        if (admInstalled && admMod is not null)
        {
            try
            {
                Type? eh = admMod.Code?.GetType("Adamantine.Core.EngineHost");
                eh?.GetMethod("Shutdown", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
            }
            catch { }
        }

        Environment.Exit(0);
    }

    private static string Esc(string? s) =>
        (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");

    private static Vector2[] BuildJourneyPath(ScenarioSpec spec)
    {
        float minX = 180f * 16f, maxX = (Main.maxTilesX - 180) * 16f;
        float minY = 60f * 16f, maxY = (Main.maxTilesY - 115) * 16f;

        if (spec.Motion == MotionProfile.HorizontalFlightSweep)
        {
            const int Samples = 80;
            int halfSpan = Math.Min(1300, (Main.maxTilesX - 440) / 2);
            int startX = Math.Clamp(Main.spawnTileX - halfSpan, 220, Main.maxTilesX - 220);
            int endX = Math.Clamp(Main.spawnTileX + halfSpan, startX + 200, Main.maxTilesX - 220);
            int surf = (int)Main.worldSurface;
            var pts = new Vector2[Samples];
            float smoothedY = FindSurfaceAirY(startX, surf) - 10;
            for (int i = 0; i < Samples; i++)
            {
                float u = i / (float)(Samples - 1);
                int tx = (int)(startX + (endX - startX) * u);
                float targetY = Math.Clamp(FindSurfaceAirY(tx, surf) - 10, 55, Main.maxTilesY - 220);
                smoothedY = i == 0 ? targetY : smoothedY * 0.7f + targetY * 0.3f;
                pts[i] = new Vector2(Math.Clamp(tx * 16f, minX, maxX), Math.Clamp(smoothedY * 16f, minY, maxY));
            }
            return pts;
        }

        if (spec.Motion == MotionProfile.BiomeGrandTour)
        {
            Point GetLm(string key, string fb) => _biomeCoords.TryGetValue(key, out Point pt) ? pt : _biomeCoords[fb];
            Point p0 = GetLm("surface_forest", "surface_forest");
            Point p1 = GetLm("savanna", "desert_sandstorm"); if (p1 == p0) p1 = GetLm("desert_sandstorm", "surface_forest");
            Point p2 = GetLm("jungle", "surface_forest");
            Point p3 = GetLm("cave_dark", "surface_forest");
            Point p4 = GetLm("underworld", "cave_dark");
            Point p5 = GetLm("ocean_water", "surface_forest");
            return new[]
            {
                new Vector2(Math.Clamp(p0.X * 16f, minX, maxX), Math.Clamp(p0.Y * 16f, minY, maxY)),
                new Vector2(Math.Clamp(p1.X * 16f, minX, maxX), Math.Clamp(p1.Y * 16f, minY, maxY)),
                new Vector2(Math.Clamp(p2.X * 16f, minX, maxX), Math.Clamp(p2.Y * 16f, minY, maxY)),
                new Vector2(Math.Clamp(p3.X * 16f, minX, maxX), Math.Clamp(p3.Y * 16f, minY, maxY)),
                new Vector2(Math.Clamp(p4.X * 16f, minX, maxX), Math.Clamp(p4.Y * 16f, minY, maxY)),
                new Vector2(Math.Clamp(p5.X * 16f, minX, maxX), Math.Clamp(p5.Y * 16f, minY, maxY)),
            };
        }

        return Array.Empty<Vector2>();
    }

    private static Vector2 EvaluateMotionPosition(ScenarioSpec spec)
    {
        float minX = 160f * 16f, maxX = (Main.maxTilesX - 160) * 16f;
        float minY = 55f * 16f, maxY = (Main.maxTilesY - 115) * 16f;

        float t;
        if (_stage == HarnessStage.Measure)
            t = Math.Clamp(_frameInStage / (float)Math.Max(1, spec.MeasureFrames - 1), 0f, 1f);
        else if (_stage == HarnessStage.Warmup && spec.WarmupFrames >= 30)
        {
            int sweepEnd = (spec.WarmupFrames * 2) / 3;
            t = _frameInStage < sweepEnd ? Math.Clamp(_frameInStage / (float)Math.Max(1, sweepEnd - 1), 0f, 1f) : 0f;
        }
        else t = 0f;

        switch (spec.Motion)
        {
            case MotionProfile.DescentToHell:
            {
                Point start = _biomeCoords.TryGetValue("jungle", out Point j) ? j : _biomeCoords["surface_forest"];
                float startX = start.X * 16f;
                float startY = Math.Clamp(start.Y * 16f, minY, maxY - 1600f);
                float y = startY + (maxY - startY) * t;
                float x = Math.Clamp(startX + MathF.Sin(t * MathF.PI * 8f) * 416f, minX, maxX);
                return new Vector2(x, Math.Clamp(y, minY, maxY));
            }
            case MotionProfile.HorizontalFlightSweep:
            case MotionProfile.BiomeGrandTour:
            {
                if (_journeyPath.Length >= 2)
                {
                    float scaled = t * (_journeyPath.Length - 1);
                    int idx = Math.Min((int)scaled, _journeyPath.Length - 2);
                    float frac = scaled - idx;
                    Vector2 a = _journeyPath[idx], b = _journeyPath[idx + 1];
                    return new Vector2(Math.Clamp(a.X + (b.X - a.X) * frac, minX, maxX), Math.Clamp(a.Y + (b.Y - a.Y) * frac, minY, maxY));
                }
                break;
            }
            case MotionProfile.MobileBossArena:
            {
                Point center = _biomeCoords["surface_forest"];
                float angle = t * MathF.PI * 8f;
                return new Vector2(
                    Math.Clamp(center.X * 16f + MathF.Sin(angle) * 840f, minX, maxX),
                    Math.Clamp(center.Y * 16f + MathF.Sin(angle * 2f) * 240f - 120f, minY, maxY));
            }
        }
        Point fb = _biomeCoords.TryGetValue(spec.BiomeKey, out Point p) ? p : _biomeCoords["surface_forest"];
        return new Vector2(Math.Clamp(fb.X * 16f, minX, maxX), Math.Clamp(fb.Y * 16f, minY, maxY));
    }

    private static void ClearAllEntities()
    {
        for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i] is not null) Main.npc[i].active = false;
        for (int i = 0; i < Main.maxProjectiles; i++) if (Main.projectile[i] is not null) Main.projectile[i].active = false;
        for (int i = 0; i < Main.maxDust; i++) if (Main.dust[i] is not null) Main.dust[i].active = false;
        for (int i = 0; i < Main.maxGore; i++) if (Main.gore[i] is not null) Main.gore[i].active = false;
        for (int i = 0; i < Main.maxItems; i++) if (Main.item[i] is not null) Main.item[i].active = false;
        for (int i = 0; i < Main.maxCombatText; i++) if (Main.combatText[i] is not null) Main.combatText[i].active = false;
    }

    private static void SpawnModpackBosses(Vector2 center)
    {
        int spawned = 0;
        var src = Entity.GetSource_NaturalSpawn();
        string[] names = { "TrojanSquirrel", "CursedCoffin", "DeviBoss", "BanishedBaron", "Lifelight" };
        if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? fargo))
        {
            for (int i = 0; i < names.Length && spawned < 3; i++)
            {
                if (fargo.TryFind<ModNPC>(names[i], out ModNPC? mn))
                {
                    float ang = (float)(i * (2.0 * Math.PI / names.Length));
                    NPC.NewNPC(src, (int)(center.X + MathF.Cos(ang) * 340f), (int)(center.Y + MathF.Sin(ang) * 200f - 140f), mn.Type);
                    spawned++;
                }
            }
        }
        if (spawned == 0) SpawnBosses(3, center);
    }

    private static void SpawnBosses(int count, Vector2 center)
    {
        if (count <= 0) return;
        int[] roster = { NPCID.EyeofCthulhu, NPCID.SkeletronPrime, NPCID.HallowBoss, NPCID.Retinazer, NPCID.Spazmatism, NPCID.TheDestroyer };
        var src = Entity.GetSource_NaturalSpawn();
        int n = Math.Min(count, roster.Length);
        for (int i = 0; i < n; i++)
        {
            float ang = (float)(i * (2.0 * Math.PI / n));
            NPC.NewNPC(src, (int)(center.X + MathF.Cos(ang) * 320f), (int)(center.Y + MathF.Sin(ang) * 220f - 140f), roster[i]);
        }
    }

    private static int CountActiveNpcs() { int c = 0; for (int i = 0; i < Main.maxNPCs; i++) if (Main.npc[i]?.active == true) c++; return c; }
    private static int CountActiveProjectiles() { int c = 0; for (int i = 0; i < Main.maxProjectiles; i++) if (Main.projectile[i]?.active == true) c++; return c; }
    private static int CountActiveDust() { int c = 0; for (int i = 0; i < Main.maxDust; i++) if (Main.dust[i]?.active == true) c++; return c; }
    private static int CountActiveGore() { int c = 0; for (int i = 0; i < Main.maxGore; i++) if (Main.gore[i]?.active == true) c++; return c; }
    private static int CountActiveItems() { int c = 0; for (int i = 0; i < Main.maxItems; i++) if (Main.item[i]?.active == true) c++; return c; }
}

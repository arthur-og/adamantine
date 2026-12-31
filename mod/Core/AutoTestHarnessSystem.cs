#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Fully automated, zero-touch headless GPU graphical &amp; performance A/B test harness.
/// Inactive (zero hooks, zero overhead) unless ADAMANTINE_AUTOTEST is set in the environment.
/// Designed to run inside `gamescope --backend headless` with an isolated `-tmlsavedirectory`
/// so real player/world saves and Steam Cloud are never touched.
/// </summary>
public sealed class AutoTestHarnessSystem : ModSystem
{
    private enum HarnessStage
    {
        Idle,
        WaitMenu,
        WaitWorldGen,
        WaitWorldEnter,
        SetupScenarioPass,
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
        public string BiomeKey { get; init; } = "surface_forest";
        public MotionProfile Motion { get; init; } = MotionProfile.None;
        public bool IsNight { get; init; }
        public bool Rain { get; init; }
        public bool Sandstorm { get; init; }
        public bool BloodMoon { get; init; }
        public bool Eclipse { get; init; }
        public bool GoblinInvasion { get; init; }
        public int BossCount { get; init; }
        public bool ProjectileBarrage { get; init; }
        public bool CustomCollidingBarrage { get; init; }
        public bool OobProjectiles { get; init; }
        public bool WormCluster { get; init; }
        public bool GoreAndTextSpam { get; init; }
        public bool ItemFlood { get; init; }
        public bool CameraPanFast { get; init; }
        public bool InventoryOpen { get; init; }
        public bool ZoomExtremes { get; init; }
        public bool DayDuskTransition { get; init; }
        public bool MpNetOffsetSim { get; init; }
        public bool TorchSaturation { get; init; }
        public bool LiquidCascade { get; init; }
        public bool FrostMoon { get; init; }
        public bool PumpkinMoon { get; init; }
        public bool PirateInvasion { get; init; }
        public bool MartianInvasion { get; init; }
        public bool LunarPillars { get; init; }
        public bool RapidMapToggle { get; init; }
        public bool CycleLightingModes { get; init; }
        public bool StaticVisualParity { get; init; }
        public bool ModpackBosses { get; init; }
        public bool KeepBuffs { get; init; }
        public int ExtraMobTarget { get; init; }
        public int ExtraDustPerTick { get; init; }
    }

    private sealed class PassMetrics
    {
        public double AvgDtMs;
        public double Fps;
        public double P50DtMs;
        public double P95DtMs;
        public double P99DtMs;
        public double MaxDtMs;
        public double AvgUpdateMs;
        public double AvgDrawMs;
        public double AvgWorkMs;
        public int Spikes;
        public int Gc0;
        public int Gc1;
        public int Gc2;
        public double AllocKbPerFrame;
        public double GcHeapMb;
        public double RssMb;
        public int ActiveNpcs;
        public int ActiveProjs;
        public double BlurAvgUs;
        public long SolidCulled;
        public long WallCulled;
        public long SpatialSkips;
        public long SpatialFiltered;
        public long FnaEmptySkips;
        public long TileVbZeroAlloc;
        public long FlameFieldSkips;
        public int GovernorLevel;
    }

    private sealed class ScenarioResult
    {
        public string Id { get; init; } = "";
        public PassMetrics Vanilla { get; set; } = new();
        public PassMetrics Adamantine { get; set; } = new();
        public bool HasVisualDiff { get; set; }
        public int MaxChannelDiff { get; set; }
        public double DiffPixelPct { get; set; }
    }

    private static readonly Dictionary<string, ScenarioSpec> AllScenarios = BuildScenarioCatalog();

    private static readonly string[] QuickPreset =
    {
        "surface_forest",
        "cave_dark",
        "underworld",
        "boss_3",
        "proj_barrage",
    };

    private static readonly string[] RenderPreset =
    {
        "surface_forest",
        "cave_dark",
        "mushroom_glow",
        "ocean_water",
        "liquid_cascade",
        "torch_god",
        "camera_pan_fast",
        "zoom_extremes",
    };

    private static readonly string[] CombatPreset =
    {
        "boss_3",
        "boss_7",
        "boss_15",
        "proj_barrage",
        "worm_boss_cluster",
        "custom_colliding_barrage",
        "oob_projectiles",
        "boss_minions_and_gore",
        "blood_moon_50x",
    };

    private static readonly string[] EventsPreset =
    {
        "rain_storm",
        "snow_blizzard",
        "desert_sandstorm",
        "goblin_invasion",
        "pirate_invasion",
        "martian_madness",
        "solar_eclipse",
        "frost_moon",
        "pumpkin_moon",
        "blood_moon_50x",
        "lunar_pillars",
    };

    private static readonly string[] StabilityPreset =
    {
        "lighting_modes",
        "map_rapid_toggle",
        "day_dusk_transition",
        "inventory_open",
        "item_flood",
        "mp_netoffset_sim",
        "zoom_extremes",
    };

    private static readonly string[] ModpackFargoSpiritPreset =
    {
        "surface_forest",
        "savanna",
        "salt_flats",
        "spirit_ocean",
        "squirrel_workshop",
        "cursed_coffin",
        "cave_dark",
        "underworld",
        "inventory_open",
        "fargo_boss",
        "proj_barrage",
        "worm_boss_cluster",
        "blood_moon_50x",
    };

    private static readonly string[] JourneyPreset =
    {
        "jungle_to_hell_descent",
        "surface_flight_sweep",
        "mobile_boss_arena",
        "biome_grand_tour",
    };

    private static readonly string[] FullPreset =
    {
        "surface_forest",
        "surface_night",
        "space_sky",
        "cave_dark",
        "mushroom_glow",
        "dungeon",
        "underworld",
        "ocean_water",
        "liquid_cascade",
        "snow_blizzard",
        "desert_sandstorm",
        "jungle",
        "evil_biome",
        "hallow",
        "sulphurous_sea",
        "sunken_sea",
        "rain_storm",
        "goblin_invasion",
        "pirate_invasion",
        "martian_madness",
        "solar_eclipse",
        "frost_moon",
        "pumpkin_moon",
        "blood_moon_50x",
        "lunar_pillars",
        "torch_god",
        "camera_pan_fast",
        "inventory_open",
        "item_flood",
        "zoom_extremes",
        "day_dusk_transition",
        "map_rapid_toggle",
        "lighting_modes",
        "mp_netoffset_sim",
        "boss_3",
        "boss_7",
        "boss_15",
        "worm_boss_cluster",
        "proj_barrage",
        "custom_colliding_barrage",
        "oob_projectiles",
        "boss_minions_and_gore",
    };

    private static bool _enabled;
    private static bool _hooksAttached;
    private static HarnessStage _stage = HarnessStage.Idle;
    private static List<ScenarioSpec> _queue = new();
    private static readonly List<ScenarioResult> _results = new();
    private static readonly Dictionary<string, Point> _biomeCoords = new(StringComparer.OrdinalIgnoreCase);

    private static int _warmupFrames = 60;
    private static int _measureFrames = 300;
    private static string _outDir = "";
    private static string _worldSeed = "adamantine-bench-v1";
    private static string _worldSize = "small";
    private static string _playerName = "AdamantineBench";
    private static string _worldName = "AdamantineBench";
    private static Point? _customCoord;
    private static string _passMode = "ab"; // ab | adm | van
    private static bool _captureVisualDiff = true;

    private static int _scenarioIdx;
    private static int _passIdx; // 0 = Vanilla (Master OFF), 1 = Adamantine (Master ON)
    private static int _frameInStage;
    private static int _menuWaitTicks;
    private static long _lastDrawTick;
    private static double[] _dtSamples = Array.Empty<double>();
    private static long _updateTicksAcc;
    private static long _drawTicksAcc;
    private static int _updateCountAcc;
    private static int _drawCountAcc;
    private static int _gc0Start, _gc1Start, _gc2Start;
    private static long _allocBytesStart;
    private static Process? _selfProc;
    private static int _spikeCount;
    private static Color[]? _vanillaBackbuffer;
    private static int _vanillaBbW, _vanillaBbH;
    private static ScenarioResult? _currentResult;
    private static int _projWaveCounter;
    private static int _peakGovernorLevel;
    private static Vector2[] _journeyPath = Array.Empty<Vector2>();
    private static readonly Random _rng = new(1337);

    internal static bool IsActive => _enabled;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        string? specEnv = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST");
        if (string.IsNullOrWhiteSpace(specEnv))
            return;

        _enabled = true;
        _stage = HarnessStage.WaitMenu;
        _results.Clear();
        _biomeCoords.Clear();
        _scenarioIdx = 0;
        _passIdx = 0;
        _menuWaitTicks = 0;

        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_FRAMES"), out int mf))
            _measureFrames = Math.Clamp(mf, 30, 3600);
        if (int.TryParse(Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_WARMUP"), out int wf))
            _warmupFrames = Math.Clamp(wf, 10, 600);

        _outDir = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_OUT")
            ?? Path.Combine(Main.SavePath, "autotest-out");
        _worldSeed = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_WORLD_SEED")
            ?? "adamantine-bench-v1";
        _worldSize = (Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_WORLD_SIZE") ?? "small").Trim().ToLowerInvariant();
        string? playerOverride = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_PLAYER");
        _playerName = string.IsNullOrWhiteSpace(playerOverride) ? "AdamantineBench" : playerOverride.Trim();
        string? worldOverride = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_WORLD");
        _worldName = string.IsNullOrWhiteSpace(worldOverride) ? "AdamantineBench" : worldOverride.Trim();
        _customCoord = null;
        string? coordOverride = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_COORD");
        if (!string.IsNullOrWhiteSpace(coordOverride))
        {
            string[] parts = coordOverride.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int cx) && int.TryParse(parts[1], out int cy))
                _customCoord = new Point(cx, cy);
        }
        _passMode = (Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_PASS_MODE") ?? "ab").Trim().ToLowerInvariant();
        if (_passMode != "adm" && _passMode != "van")
            _passMode = "ab";
        _captureVisualDiff = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_VISUAL_DIFF") != "0" && _passMode == "ab";

        _queue = ResolveQueue(specEnv.Trim());
        _dtSamples = new double[_measureFrames];

        // Force complete silence during automated headless runs regardless of config.json
        Main.musicVolume = 0f;
        Main.soundVolume = 0f;
        Main.ambientVolume = 0f;

        Console.WriteLine($"[Adamantine AutoTest] Enabled: {_queue.Count} scenarios, warmup={_warmupFrames}f, measure={_measureFrames}f, worldSize={_worldSize}, passMode={_passMode}, out={_outDir}");

        if (!_hooksAttached)
        {
            On_Main.DoUpdate += OnDoUpdate;
            On_Main.DoDraw += OnDoDraw;
            _hooksAttached = true;
        }
    }

    public override void Unload()
    {
        if (_hooksAttached)
        {
            On_Main.DoUpdate -= OnDoUpdate;
            On_Main.DoDraw -= OnDoDraw;
            _hooksAttached = false;
        }
        _enabled = false;
        _stage = HarnessStage.Idle;
        _vanillaBackbuffer = null;
        _currentResult = null;
        _dtSamples = Array.Empty<double>();
        _journeyPath = Array.Empty<Vector2>();
        _queue.Clear();
        _results.Clear();
        _biomeCoords.Clear();
        _selfProc?.Dispose();
        _selfProc = null;
    }

    private static Dictionary<string, ScenarioSpec> BuildScenarioCatalog()
    {
        var d = new Dictionary<string, ScenarioSpec>(StringComparer.OrdinalIgnoreCase);
        void Add(ScenarioSpec s) => d[s.Id] = s;

        Add(new ScenarioSpec { Id = "surface_forest", BiomeKey = "surface_forest", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "surface_night", BiomeKey = "surface_forest", IsNight = true, StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "space_sky", BiomeKey = "space_sky", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "cave_dark", BiomeKey = "cave_dark", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "mushroom_glow", BiomeKey = "mushroom_glow", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "dungeon", BiomeKey = "dungeon", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "underworld", BiomeKey = "underworld", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "ocean_water", BiomeKey = "ocean_water", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "liquid_cascade", BiomeKey = "ocean_water", LiquidCascade = true });
        Add(new ScenarioSpec { Id = "snow_blizzard", BiomeKey = "snow_blizzard", Rain = true });
        Add(new ScenarioSpec { Id = "desert_sandstorm", BiomeKey = "desert_sandstorm", Sandstorm = true });
        Add(new ScenarioSpec { Id = "jungle", BiomeKey = "jungle", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "evil_biome", BiomeKey = "evil_biome", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "hallow", BiomeKey = "hallow", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "sulphurous_sea", BiomeKey = "ocean_water", Rain = true });
        Add(new ScenarioSpec { Id = "sunken_sea", BiomeKey = "cave_dark", LiquidCascade = true });
        Add(new ScenarioSpec { Id = "rain_storm", BiomeKey = "surface_forest", Rain = true });
        Add(new ScenarioSpec { Id = "goblin_invasion", BiomeKey = "surface_forest", GoblinInvasion = true, ExtraMobTarget = 60 });
        Add(new ScenarioSpec { Id = "pirate_invasion", BiomeKey = "surface_forest", PirateInvasion = true, ExtraMobTarget = 60 });
        Add(new ScenarioSpec { Id = "martian_madness", BiomeKey = "surface_forest", MartianInvasion = true, ExtraMobTarget = 60 });
        Add(new ScenarioSpec { Id = "solar_eclipse", BiomeKey = "surface_forest", Eclipse = true, ExtraMobTarget = 60 });
        Add(new ScenarioSpec { Id = "frost_moon", BiomeKey = "surface_forest", IsNight = true, FrostMoon = true, ExtraMobTarget = 80 });
        Add(new ScenarioSpec { Id = "pumpkin_moon", BiomeKey = "surface_forest", IsNight = true, PumpkinMoon = true, ExtraMobTarget = 80 });
        Add(new ScenarioSpec { Id = "blood_moon_50x", BiomeKey = "surface_forest", IsNight = true, BloodMoon = true, ExtraMobTarget = 150, ExtraDustPerTick = 120 });
        Add(new ScenarioSpec { Id = "lunar_pillars", BiomeKey = "surface_forest", IsNight = true, LunarPillars = true, ExtraMobTarget = 60 });
        Add(new ScenarioSpec { Id = "torch_god", BiomeKey = "cave_dark", TorchSaturation = true });
        Add(new ScenarioSpec { Id = "camera_pan_fast", BiomeKey = "surface_forest", CameraPanFast = true });
        Add(new ScenarioSpec { Id = "inventory_open", BiomeKey = "surface_forest", BossCount = 3, InventoryOpen = true });
        Add(new ScenarioSpec { Id = "item_flood", BiomeKey = "surface_forest", ItemFlood = true });
        Add(new ScenarioSpec { Id = "zoom_extremes", BiomeKey = "surface_forest", ZoomExtremes = true });
        Add(new ScenarioSpec { Id = "day_dusk_transition", BiomeKey = "surface_forest", DayDuskTransition = true });
        Add(new ScenarioSpec { Id = "map_rapid_toggle", BiomeKey = "surface_forest", RapidMapToggle = true });
        Add(new ScenarioSpec { Id = "lighting_modes", BiomeKey = "cave_dark", CycleLightingModes = true });
        Add(new ScenarioSpec { Id = "mp_netoffset_sim", BiomeKey = "surface_forest", BossCount = 3, ProjectileBarrage = true, MpNetOffsetSim = true });
        Add(new ScenarioSpec { Id = "boss_3", BiomeKey = "surface_forest", IsNight = true, Rain = true, BossCount = 3 });
        Add(new ScenarioSpec { Id = "boss_7", BiomeKey = "surface_forest", IsNight = true, Rain = true, BossCount = 7 });
        Add(new ScenarioSpec { Id = "boss_15", BiomeKey = "surface_forest", IsNight = true, Rain = true, BossCount = 15 });
        Add(new ScenarioSpec { Id = "worm_boss_cluster", BiomeKey = "surface_forest", IsNight = true, WormCluster = true, ProjectileBarrage = true });
        Add(new ScenarioSpec { Id = "proj_barrage", BiomeKey = "surface_forest", IsNight = true, BossCount = 3, ProjectileBarrage = true });
        Add(new ScenarioSpec { Id = "custom_colliding_barrage", BiomeKey = "surface_forest", IsNight = true, BossCount = 3, CustomCollidingBarrage = true });
        Add(new ScenarioSpec { Id = "oob_projectiles", BiomeKey = "surface_forest", IsNight = true, BossCount = 3, OobProjectiles = true });
        Add(new ScenarioSpec { Id = "boss_minions_and_gore", BiomeKey = "surface_forest", IsNight = true, BossCount = 3, GoreAndTextSpam = true });
        // Fargo's Souls 2.0 + Spirit Reforged targeted scenarios (fallback gracefully when mods absent)
        Add(new ScenarioSpec { Id = "savanna", BiomeKey = "savanna", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "salt_flats", BiomeKey = "salt_flats", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "spirit_ocean", BiomeKey = "spirit_ocean", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "squirrel_workshop", BiomeKey = "squirrel_workshop", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "cursed_coffin", BiomeKey = "cursed_coffin", StaticVisualParity = true });
        Add(new ScenarioSpec { Id = "fargo_boss", BiomeKey = "surface_forest", IsNight = true, ModpackBosses = true, ProjectileBarrage = true });
        Add(new ScenarioSpec { Id = "custom_spot", BiomeKey = "custom_spot", IsNight = true, KeepBuffs = true });
        // Long continuous traversal & mobile combat scenarios (--journey, default 900f / ~15s per pass)
        Add(new ScenarioSpec { Id = "jungle_to_hell_descent", BiomeKey = "jungle", Motion = MotionProfile.DescentToHell });
        Add(new ScenarioSpec { Id = "surface_flight_sweep", BiomeKey = "surface_forest", Motion = MotionProfile.HorizontalFlightSweep });
        Add(new ScenarioSpec { Id = "mobile_boss_arena", BiomeKey = "surface_forest", Motion = MotionProfile.MobileBossArena, IsNight = true, Rain = true, BossCount = 3, ModpackBosses = true, ProjectileBarrage = true, ExtraDustPerTick = 40 });
        Add(new ScenarioSpec { Id = "biome_grand_tour", BiomeKey = "surface_forest", Motion = MotionProfile.BiomeGrandTour });
        return d;
    }

    private static List<ScenarioSpec> ResolveQueue(string specEnv)
    {
        var list = new List<ScenarioSpec>();
        IEnumerable<string> names = specEnv.ToLowerInvariant() switch
        {
            "quick" or "1" => QuickPreset,
            "render" => RenderPreset,
            "combat" => CombatPreset,
            "events" => EventsPreset,
            "stability" => StabilityPreset,
            "fargo_spirit" or "modpack" => ModpackFargoSpiritPreset,
            "journey" or "traversal" => JourneyPreset,
            "full" or "all" => FullPreset,
            _ => specEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        };

        foreach (string n in names)
        {
            if (AllScenarios.TryGetValue(n, out ScenarioSpec? s))
                list.Add(s);
            else
                Console.WriteLine($"[Adamantine AutoTest] WARN: unknown scenario '{n}', skipping.");
        }

        if (list.Count == 0)
            list.Add(AllScenarios["surface_forest"]);
        return list;
    }

    private static void OnDoUpdate(On_Main.orig_DoUpdate orig, Main self, ref GameTime gameTime)
    {
        if (!_enabled)
        {
            orig(self, ref gameTime);
            return;
        }

        // Drive state transitions before vanilla update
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
                    Console.WriteLine("[Adamantine AutoTest] World ready, entering world...");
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
                    _passIdx = _passMode == "adm" ? 1 : 0;
                    _stage = HarnessStage.SetupScenarioPass;
                }
                return;

            case HarnessStage.SetupScenarioPass:
                SetupCurrentPass();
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
                    _updateCountAcc++;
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

        long now = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        long drawElapsed = Stopwatch.GetTimestamp() - now;

        if (_stage == HarnessStage.Warmup)
        {
            _lastDrawTick = now;
            if (++_frameInStage >= _warmupFrames)
            {
                BeginMeasurePhase();
            }
            return;
        }

        // HarnessStage.Measure
        if (_lastDrawTick != 0)
        {
            double dtMs = (now - _lastDrawTick) * 1000.0 / Stopwatch.Frequency;
            if (dtMs > 25.0)
                _spikeCount++;
            if (_frameInStage < _measureFrames)
                _dtSamples[_frameInStage] = dtMs;
        }
        _lastDrawTick = now;
        _drawTicksAcc += drawElapsed;
        _drawCountAcc++;
        int govLvl = FrameBudgetGovernorSystem.CurrentLevel;
        if (govLvl > _peakGovernorLevel)
            _peakGovernorLevel = govLvl;

        if (++_frameInStage >= _measureFrames)
        {
            CompleteCurrentPass();
        }
    }

    private static void TickWaitMenu()
    {
        if (!Main.gameMenu)
            return;

        // Wait ~30 frames for initial title screen & mod PostSetupContent to settle
        if (++_menuWaitTicks < 30 || Main.menuMode != 0)
            return;

        Console.WriteLine("[Adamantine AutoTest] Bootstrapping disposable test player & world...");
        Main.LoadPlayers();
        PlayerFileData? pfd = FindBenchPlayer();
        if (pfd is null)
        {
            var p = new Player
            {
                name = "AdamantineBench",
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
            Console.WriteLine($"[Adamantine AutoTest] Generating disposable {_worldSize} world ({wx}x{wy}, seed={_worldSeed})...");
            Main.maxTilesX = wx;
            Main.maxTilesY = wy;
            Main.worldName = "AdamantineBench";
            Main.GameMode = GameModeID.Normal;
            Main.ActiveWorldFileData = WorldFile.CreateMetadata(Main.worldName, cloudSave: false, Main.GameMode);
            Main.ActiveWorldFileData.SetSeed(_worldSeed);
            WorldGen.CreateNewWorld();
            _stage = HarnessStage.WaitWorldGen;
            return;
        }

        Console.WriteLine($"[Adamantine AutoTest] Reusing cached world '{wfd.Name}' ({Path.GetFileName(wfd.Path)})...");
        Main.ActiveWorldFileData = wfd;
        WorldGen.playWorld();
        _stage = HarnessStage.WaitWorldEnter;
    }

    private static PlayerFileData? FindBenchPlayer()
    {
        foreach (PlayerFileData p in Main.PlayerList)
        {
            if (p?.Player is null)
                continue;
            string fileStem = string.IsNullOrEmpty(p.Path) ? string.Empty : Path.GetFileNameWithoutExtension(p.Path);
            if (string.Equals(p.Player.name, _playerName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileStem, _playerName, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    private static WorldFileData? FindBenchWorld()
    {
        foreach (WorldFileData w in Main.WorldList)
        {
            if (w is null)
                continue;
            string fileStem = string.IsNullOrEmpty(w.Path) ? string.Empty : Path.GetFileNameWithoutExtension(w.Path);
            if (string.Equals(w.Name, _worldName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileStem, _worldName, StringComparison.OrdinalIgnoreCase))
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
        _biomeCoords["custom_spot"] = _customCoord.HasValue
            ? new Point(Math.Clamp(_customCoord.Value.X, 45, w - 45), Math.Clamp(_customCoord.Value.Y, 45, h - 180))
            : spawn;
        _biomeCoords["space_sky"] = new Point(Main.spawnTileX, 45);
        _biomeCoords["cave_dark"] = new Point(Main.spawnTileX, Math.Clamp(rock + 90, rock + 30, h - 250));
        _biomeCoords["underworld"] = new Point(Main.spawnTileX, h - 120);
        Point? westOcean = FindOceanWaterSurface(80, 420, surf, fromRight: false);
        Point? eastOcean = FindOceanWaterSurface(w - 420, w - 80, surf, fromRight: true);
        _biomeCoords["ocean_water"] = westOcean ?? new Point(140, Math.Max(60, surf - 25));
        _biomeCoords["dungeon"] = new Point(Math.Clamp(Main.dungeonX, 120, w - 120), Math.Clamp(Main.dungeonY + 12, 80, h - 220));

        Point? snow = null, desert = null, jungle = null, evil = null, hallow = null, mushroom = null;

        // Fast strided scan across the world for biome landmarks
        for (int x = 180; x < w - 180; x += 6)
        {
            int yStart = Math.Max(50, surf - 120);
            int yEnd = Math.Min(h - 200, rock + 160);
            for (int y = yStart; y < yEnd; y += 4)
            {
                Tile t = Main.tile[x, y];
                if (!t.HasTile)
                    continue;
                ushort type = t.TileType;
                if (snow is null && y < surf + 40 && (type == TileID.SnowBlock || type == TileID.IceBlock))
                    snow = new Point(x, FindSurfaceAirY(x, y));
                else if (desert is null && y < surf + 40 && (type == TileID.Sand || type == TileID.HardenedSand) && x > 380 && x < w - 380)
                    desert = new Point(x, FindSurfaceAirY(x, y));
                else if (jungle is null && y < surf + 60 && type == TileID.JungleGrass)
                    jungle = new Point(x, FindSurfaceAirY(x, y));
                else if (evil is null && y < surf + 60 && (type == TileID.CorruptGrass || type == TileID.Ebonstone || type == TileID.CrimsonGrass || type == TileID.Crimstone))
                    evil = new Point(x, FindSurfaceAirY(x, y));
                else if (hallow is null && (type == TileID.HallowedGrass || type == TileID.Pearlstone))
                    hallow = new Point(x, FindSurfaceAirY(x, y));
                else if (mushroom is null && y > surf + 20 && type == TileID.MushroomGrass)
                    mushroom = new Point(x, y - 3);
            }
        }

        // If pre-Hardmode world has no Hallow yet, create a deterministic 60x20 Hallow patch in the disposable world
        if (hallow is null)
        {
            int hx = Math.Clamp(Main.spawnTileX + 260, 300, w - 300);
            int hy = FindSurfaceAirY(hx, surf);
            for (int x = hx - 30; x <= hx + 30; x++)
            {
                for (int y = hy + 2; y <= hy + 18; y++)
                {
                    Tile t = Main.tile[x, y];
                    t.HasTile = true;
                    t.TileType = TileID.Pearlstone;
                }
            }
            hallow = new Point(hx, hy - 2);
        }

        _biomeCoords["snow_blizzard"] = snow ?? spawn;
        _biomeCoords["desert_sandstorm"] = desert ?? spawn;
        _biomeCoords["jungle"] = jungle ?? spawn;
        _biomeCoords["evil_biome"] = evil ?? spawn;
        _biomeCoords["hallow"] = hallow.Value;
        _biomeCoords["mushroom_glow"] = mushroom ?? _biomeCoords["cave_dark"];

        // Dynamic Spirit Reforged + Fargo's Souls 2.0 landmark discovery
        DiscoverModpackBiomes(w, h, surf, rock, spawn, eastOcean ?? _biomeCoords["ocean_water"]);

        // Ensure clean air pockets at underground test spots so the player doesn't suffocate or clip
        ClearAirPocket(_biomeCoords["cave_dark"], 4, 3);
        ClearAirPocket(_biomeCoords["underworld"], 4, 3);
        ClearAirPocket(_biomeCoords["mushroom_glow"], 4, 3);
        ClearAirPocket(_biomeCoords["dungeon"], 4, 3);
        if (_biomeCoords.TryGetValue("cursed_coffin", out Point cc))
        {
            ClearAirPocket(cc, 6, 4);
            PlaceTestTorch(cc.X - 4, cc.Y - 2);
            PlaceTestTorch(cc.X + 4, cc.Y - 2);
            PlaceTestTorch(cc.X - 4, cc.Y + 2);
            PlaceTestTorch(cc.X + 4, cc.Y + 2);
        }

        Console.WriteLine(
            $"[Adamantine AutoTest] Discovered {_biomeCoords.Count} biome landmarks " +
            $"(ocean_water={_biomeCoords["ocean_water"].X},{_biomeCoords["ocean_water"].Y}, " +
            $"spirit_ocean={_biomeCoords["spirit_ocean"].X},{_biomeCoords["spirit_ocean"].Y}).");
    }

    private static void DiscoverModpackBiomes(int w, int h, int surf, int rock, Point spawn, Point ocean)
    {
        var savannaTiles = new HashSet<ushort>();
        var saltTiles = new HashSet<ushort>();
        var coffinTiles = new HashSet<ushort>();
        var squirrelTiles = new HashSet<ushort>();

        if (ModLoader.TryGetMod("SpiritReforged", out Mod? spirit))
        {
            for (ushort t = TileID.Count; t < TileLoader.TileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null || mt.Mod != spirit)
                    continue;
                string n = mt.Name;
                if (n.Equals("SaltBlock", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("SaltBlockReflective", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("SaltBlockDull", StringComparison.OrdinalIgnoreCase))
                    saltTiles.Add(t);
                else if (n.Contains("SavannaGrass", StringComparison.OrdinalIgnoreCase) ||
                         n.Contains("SavannaDirt", StringComparison.OrdinalIgnoreCase))
                    savannaTiles.Add(t);
            }
        }

        if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? fargo))
        {
            for (ushort t = TileID.Count; t < TileLoader.TileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null || mt.Mod != fargo)
                    continue;
                string n = mt.Name;
                if (n.Contains("Coffin", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Cursed", StringComparison.OrdinalIgnoreCase))
                    coffinTiles.Add(t);
                else if (n.Contains("Squirrel", StringComparison.OrdinalIgnoreCase) ||
                         n.Contains("Workshop", StringComparison.OrdinalIgnoreCase))
                    squirrelTiles.Add(t);
            }
        }

        Point? savanna = null, saltFlats = null, coffin = null, squirrel = null;
        bool needAny = savannaTiles.Count > 0 || saltTiles.Count > 0 || coffinTiles.Count > 0 || squirrelTiles.Count > 0;
        if (needAny)
        {
            for (int x = 140; x < w - 140; x += 4)
            {
                int yStart = Math.Max(40, surf - 140);
                int yEnd = Math.Min(h - 180, rock + 240);
                for (int y = yStart; y < yEnd; y += 3)
                {
                    Tile t = Main.tile[x, y];
                    if (!t.HasTile)
                        continue;
                    ushort type = t.TileType;
                    if (savanna is null && y < surf + 80 && savannaTiles.Contains(type))
                        savanna = new Point(x, FindSurfaceAirY(x, y));
                    else if (saltFlats is null && y < surf + 80 && saltTiles.Contains(type))
                        saltFlats = new Point(x, FindSurfaceAirY(x, y));
                    else if (coffin is null && coffinTiles.Contains(type))
                        coffin = new Point(x, Math.Max(60, y - 3));
                    else if (squirrel is null && squirrelTiles.Contains(type))
                        squirrel = new Point(x, FindSurfaceAirY(x, y));
                }
            }
        }

        // Also check Squirrel NPC location if tile match missed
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
        _biomeCoords["salt_flats"] = saltFlats ?? spawn;
        _biomeCoords["spirit_ocean"] = ocean;
        _biomeCoords["cursed_coffin"] = coffin ?? _biomeCoords["desert_sandstorm"];
        _biomeCoords["squirrel_workshop"] = squirrel ?? spawn;

        Console.WriteLine(
            $"[Adamantine AutoTest] Modpack landmarks: savanna={(savanna.HasValue ? $"{savanna.Value.X},{savanna.Value.Y}" : "fallback")} " +
            $"salt_flats={(saltFlats.HasValue ? $"{saltFlats.Value.X},{saltFlats.Value.Y}" : "fallback")} " +
            $"coffin={(coffin.HasValue ? $"{coffin.Value.X},{coffin.Value.Y}" : "fallback")} " +
            $"squirrel={(squirrel.HasValue ? $"{squirrel.Value.X},{squirrel.Value.Y}" : "fallback")}");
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
                if (t.HasTile && Main.tileSolid[t.TileType])
                    break; // Hit dry land / hill before finding ocean water

                if (t.LiquidAmount > 128 && t.LiquidType == LiquidID.Water)
                {
                    // Require at least 8 vertical tiles of water so we pick real ocean water, not a puddle
                    int depth = 0;
                    for (int dy = 1; dy <= 10 && y + dy < Main.maxTilesY - 10; dy++)
                    {
                        Tile below = Main.tile[x, y + dy];
                        if (!below.HasTile && below.LiquidAmount > 128 && below.LiquidType == LiquidID.Water)
                            depth++;
                        else
                            break;
                    }
                    if (depth >= 8)
                        return new Point(x, Math.Max(55, y - 4));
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

        // Scan downward from sky to hit the true sunlit surface (avoid stopping inside dark caves/water).
        int openAirRun = 0;
        for (int y = top; y <= bottom; y++)
        {
            Tile t = Main.tile[tx, y];
            if (!t.HasTile && t.LiquidAmount == 0)
            {
                openAirRun++;
                continue;
            }
            if (t.HasTile && Main.tileSolid[t.TileType] && openAirRun >= 10)
                return Math.Max(55, y - 4);
            openAirRun = 0;
        }

        int fallbackY = Math.Clamp(startY, 60, Main.maxTilesY - 220);
        while (fallbackY > 50 && Main.tile[tx, fallbackY].HasTile)
            fallbackY--;
        return Math.Max(55, fallbackY - 3);
    }

    private static void PlaceTestTorch(int x, int y)
    {
        if (x <= 20 || x >= Main.maxTilesX - 20 || y <= 20 || y >= Main.maxTilesY - 20)
            return;
        Tile t = Main.tile[x, y];
        t.HasTile = true;
        t.TileType = TileID.Torches;
        t.TileFrameX = 0;
        t.TileFrameY = 0;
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
                    t.HasTile = false;
                    t.LiquidAmount = 0;
                }
            }
        }
    }

    private static void SetupCurrentPass()
    {
        ScenarioSpec spec = _queue[_scenarioIdx];
        if (_passIdx == 0 || _passMode == "adm")
        {
            _currentResult = new ScenarioResult { Id = spec.Id };
            _vanillaBackbuffer = null;
        }

        bool adamantineOn = _passIdx == 1;
        AdamantineConfig.SetMasterEnabled(adamantineOn);
        Lighting.Mode = LightMode.Color;
        Main.mapFullscreen = false;

        // Reset stats for clean per-pass telemetry
        FastLightSystem.ResetErrors();
        FastBlackSolidCullSystem.ResetStats();
        FastAllocHooksSystem.ResetStats();
        SpatialGridSystem.ResetStats();
        FastFnaBatchSystem.ResetStats();
        FastLiquidSystem.ResetStats();
        FastModCompatSystem.ResetStats();
        FrameBudgetGovernorSystem.ResetState();

        ClearAllEntities();

        // Teleport disposable player to exact landmark (or precomputed journey start)
        _journeyPath = BuildJourneyPath(spec);
        Point tilePos = _biomeCoords.TryGetValue(spec.BiomeKey, out Point p) ? p : _biomeCoords["surface_forest"];
        Vector2 startWorldPos = _journeyPath.Length > 0 ? _journeyPath[0] : new Vector2(tilePos.X * 16f, tilePos.Y * 16f);
        Player plr = Main.LocalPlayer;
        plr.Teleport(startWorldPos, -1);
        plr.velocity = Vector2.Zero;
        plr.statLife = plr.statLifeMax2;
        plr.statMana = plr.statManaMax2;
        plr.immune = true;
        plr.immuneTime = 600;
        plr.lavaImmune = true;
        plr.creativeGodMode = true;
        if (!spec.KeepBuffs)
        {
            for (int b = 0; b < Player.MaxBuffs; b++)
            {
                plr.buffType[b] = 0;
                plr.buffTime[b] = 0;
            }
        }

        // Lock time, weather, events
        Main.dayTime = !spec.IsNight;
        Main.time = spec.IsNight ? 16200.0 : 27000.0;
        Main.musicVolume = 0f;
        Main.soundVolume = 0f;
        Main.ambientVolume = 0f;
        Main.bloodMoon = spec.BloodMoon;
        Main.eclipse = spec.Eclipse;
        Main.snowMoon = spec.FrostMoon;
        Main.pumpkinMoon = spec.PumpkinMoon;
        Main.playerInventory = spec.InventoryOpen;
        Main.mapFullscreen = false;
        Lighting.Mode = LightMode.Color;
        Main.GameZoomTarget = 1.0f;

        if (spec.GoblinInvasion)
        {
            Main.invasionType = InvasionID.GoblinArmy;
            Main.invasionSize = 200;
        }
        else if (spec.PirateInvasion)
        {
            Main.invasionType = InvasionID.PirateInvasion;
            Main.invasionSize = 200;
        }
        else if (spec.MartianInvasion)
        {
            Main.invasionType = InvasionID.MartianMadness;
            Main.invasionSize = 200;
        }
        else
        {
            Main.invasionType = 0;
            Main.invasionSize = 0;
        }

        if (spec.Rain)
        {
            Main.StartRain();
            Main.maxRaining = 0.9f;
            Main.cloudAlpha = 0.9f;
        }
        else
        {
            Main.StopRain();
            Main.maxRaining = 0f;
            Main.cloudAlpha = 0f;
        }

        if (spec.Sandstorm)
            Sandstorm.StartSandstorm();
        else
            Sandstorm.StopSandstorm();

        // Spawn deterministic bosses / mobs / stress fixtures
        SpawnBosses(spec.BossCount, plr.Center);
        if (spec.ModpackBosses)
            SpawnModpackBosses(plr.Center);
        if (spec.WormCluster)
        {
            var src = Entity.GetSource_NaturalSpawn();
            NPC.NewNPC(src, (int)plr.Center.X - 240, (int)plr.Center.Y - 120, NPCID.TheDestroyer);
            NPC.NewNPC(src, (int)plr.Center.X + 240, (int)plr.Center.Y - 120, NPCID.TheDestroyer);
            NPC.NewNPC(src, (int)plr.Center.X, (int)plr.Center.Y - 220, NPCID.EaterofWorldsHead);
        }
        if (spec.LunarPillars)
        {
            var src = Entity.GetSource_NaturalSpawn();
            NPC.NewNPC(src, (int)plr.Center.X - 360, (int)plr.Center.Y - 140, NPCID.LunarTowerSolar);
            NPC.NewNPC(src, (int)plr.Center.X - 120, (int)plr.Center.Y - 140, NPCID.LunarTowerVortex);
            NPC.NewNPC(src, (int)plr.Center.X + 120, (int)plr.Center.Y - 140, NPCID.LunarTowerNebula);
            NPC.NewNPC(src, (int)plr.Center.X + 360, (int)plr.Center.Y - 140, NPCID.LunarTowerStardust);
        }
        if (spec.TorchSaturation)
        {
            for (int dx = -24; dx <= 24; dx += 4)
            {
                for (int dy = -12; dy <= 12; dy += 4)
                {
                    int tx = Math.Clamp(tilePos.X + dx, 40, Main.maxTilesX - 40);
                    int ty = Math.Clamp(tilePos.Y + dy, 40, Main.maxTilesY - 40);
                    Tile t = Main.tile[tx, ty];
                    t.HasTile = true;
                    t.TileType = TileID.Torches;
                    t.TileFrameX = 0;
                    t.TileFrameY = 0;
                }
            }
        }
        if (spec.LiquidCascade)
        {
            for (int dx = -16; dx <= 16; dx += 4)
            {
                int tx = Math.Clamp(tilePos.X + dx, 40, Main.maxTilesX - 40);
                int ty = Math.Clamp(tilePos.Y - 10, 40, Main.maxTilesY - 40);
                Tile t = Main.tile[tx, ty];
                t.HasTile = false;
                t.LiquidType = LiquidID.Water;
                t.LiquidAmount = 255;
            }
        }
        if (spec.ItemFlood)
        {
            var src = Entity.GetSource_NaturalSpawn();
            for (int i = 0; i < 320; i++)
            {
                Vector2 pos = plr.Center + new Vector2(_rng.Next(-500, 500), _rng.Next(-200, 60));
                Item.NewItem(src, pos, ItemID.CopperCoin, 1, noBroadcast: true);
            }
        }
        if (spec.ExtraMobTarget > 0)
            MaintainExtraMobs(spec, plr.Center);

        _projWaveCounter = 0;
        _peakGovernorLevel = 0;
        _frameInStage = 0;
        _lastDrawTick = 0;
        _stage = HarnessStage.Warmup;

        Console.WriteLine($"[Adamantine AutoTest] [{_scenarioIdx + 1}/{_queue.Count}] {spec.Id} | Pass={(_passIdx == 0 ? "VANILLA" : "ADAMANTINE")} (warmup={_warmupFrames}f, measure={_measureFrames}f)...");
    }

    private static void MaintainScenarioState()
    {
        ScenarioSpec spec = _queue[_scenarioIdx];
        Player plr = Main.LocalPlayer;
        if (plr is null || !plr.active)
            return;

        // Keep player alive, pinned (or panning), and time/weather stable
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
            float panOffsetPx = spec.CameraPanFast ? MathF.Sin(_projWaveCounter * 0.05f) * 2400f : 0f;
            float px = Math.Clamp(tilePos.X * 16f + panOffsetPx, 1600f, (Main.maxTilesX - 100) * 16f);
            plr.position = new Vector2(px, tilePos.Y * 16f);
        }

        if (spec.DayDuskTransition)
        {
            Main.dayTime = ((_projWaveCounter / 90) & 1) == 0;
            Main.time = Main.dayTime ? (_projWaveCounter * 600.0) % 54000.0 : (_projWaveCounter * 360.0) % 32400.0;
        }
        else
        {
            Main.dayTime = !spec.IsNight;
            Main.time = spec.IsNight ? 16200.0 : 27000.0;
        }
        Main.musicVolume = 0f;
        Main.soundVolume = 0f;
        Main.ambientVolume = 0f;
        Main.playerInventory = spec.InventoryOpen;

        if (spec.ZoomExtremes && (_frameInStage % 60 == 0))
            Main.GameZoomTarget = Main.GameZoomTarget < 1.5f ? 2.0f : 1.0f;

        if (spec.MpNetOffsetSim)
        {
            float ox = MathF.Sin(_projWaveCounter * 0.35f) * 24f;
            float oy = MathF.Cos(_projWaveCounter * 0.25f) * 16f;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC n = Main.npc[i];
                if (n is not null && n.active && n.boss)
                    n.netOffset = new Vector2(ox, oy);
            }
        }

        if (spec.RapidMapToggle && (_frameInStage % 6 == 0))
            Main.mapFullscreen = !Main.mapFullscreen;

        if (spec.CycleLightingModes && _stage == HarnessStage.Measure)
        {
            int phase = (_frameInStage * 5) / Math.Max(1, _measureFrames);
            Lighting.Mode = phase switch
            {
                0 => LightMode.Color,
                1 => LightMode.White,
                2 => LightMode.Retro,
                3 => LightMode.Trippy,
                _ => LightMode.Color,
            };
        }

        if (spec.ExtraMobTarget > 0 && (_projWaveCounter % 15 == 0))
            MaintainExtraMobs(spec, plr.Center);

        // Keep bosses alive throughout long mobile_boss_arena passes so combat load stays sustained for all 900+ frames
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
                if ((uint)d < (uint)Main.dust.Length)
                    Main.dust[d].noGravity = true;
            }
        }

        if (spec.GoreAndTextSpam && (_projWaveCounter % 3 == 0))
        {
            var src = Entity.GetSource_NaturalSpawn();
            for (int i = 0; i < 8; i++)
            {
                Vector2 gp = plr.Center + new Vector2(_rng.Next(-800, 800), _rng.Next(-450, 250));
                Gore.NewGore(src, gp, new Vector2(_rng.Next(-4, 5), _rng.Next(-4, 2)), GoreID.Smoke1);
            }
            for (int i = 0; i < 6; i++)
            {
                var r = new Rectangle((int)plr.Center.X + _rng.Next(-500, 500), (int)plr.Center.Y + _rng.Next(-260, 120), 8, 8);
                CombatText.NewText(r, Color.OrangeRed, _rng.Next(10, 999));
            }
        }

        if (spec.CustomCollidingBarrage && (_projWaveCounter % 4 == 0))
        {
            int activeProjs = CountActiveProjectiles();
            if (activeProjs < 260)
            {
                int toSpawn = Math.Min(32, 260 - activeProjs);
                var src = Entity.GetSource_NaturalSpawn();
                for (int i = 0; i < toSpawn; i++)
                {
                    float ang = (float)(i * (2.0 * Math.PI / toSpawn) + _projWaveCounter * 0.17);
                    Vector2 vel = new(MathF.Cos(ang) * 10f, MathF.Sin(ang) * 10f);
                    // Vanilla special Colliding types (Moon Leech/Solar Eruption/Phantasm/etc.) to stress fb=custom
                    int pType = (i & 1) == 0 ? ProjectileID.SolarWhipSword : ProjectileID.LastPrismLaser;
                    int idx = Projectile.NewProjectile(src, plr.Center + vel * 3f, vel, pType, 20, 0f, plr.whoAmI);
                    if ((uint)idx < (uint)Main.projectile.Length)
                        Main.projectile[idx].timeLeft = 150;
                }
            }
        }

        if (spec.OobProjectiles && (_projWaveCounter % 4 == 0))
        {
            int activeProjs = CountActiveProjectiles();
            if (activeProjs < 320)
            {
                int toSpawn = Math.Min(40, 320 - activeProjs);
                var src = Entity.GetSource_NaturalSpawn();
                for (int i = 0; i < toSpawn; i++)
                {
                    // Spawn far outside the SpatialGrid window (+/-4096px) to exercise fb=oob safely
                    float side = (i & 1) == 0 ? -1f : 1f;
                    Vector2 pos = plr.Center + new Vector2(side * (4400f + _rng.Next(0, 600)), _rng.Next(-3000, 3000));
                    Vector2 vel = new(-side * 12f, 0f);
                    int idx = Projectile.NewProjectile(src, pos, vel, ProjectileID.WoodenArrowFriendly, 10, 0f, plr.whoAmI);
                    if ((uint)idx < (uint)Main.projectile.Length)
                        Main.projectile[idx].timeLeft = 180;
                }
            }
        }

        if (spec.ProjectileBarrage && (_projWaveCounter % 4 == 0))
        {
            // Maintain ~350-450 active projectiles firing across the boss arena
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
                    if ((uint)idx < (uint)Main.projectile.Length)
                        Main.projectile[idx].timeLeft = 180;
                }
            }
        }

        _projWaveCounter++;
    }

    private static void BeginMeasurePhase()
    {
        _stage = HarnessStage.Measure;
        _frameInStage = 0;
        _updateTicksAcc = 0;
        _drawTicksAcc = 0;
        _updateCountAcc = 0;
        _drawCountAcc = 0;
        _spikeCount = 0;
        _gc0Start = GC.CollectionCount(0);
        _gc1Start = GC.CollectionCount(1);
        _gc2Start = GC.CollectionCount(2);
        _allocBytesStart = GC.GetTotalAllocatedBytes(false);
        _peakGovernorLevel = FrameBudgetGovernorSystem.CurrentLevel;
        _selfProc ??= Process.GetCurrentProcess();
    }

    private static Vector2[] BuildJourneyPath(ScenarioSpec spec)
    {
        float minX = 180f * 16f;
        float maxX = (Main.maxTilesX - 180) * 16f;
        float minY = 60f * 16f;
        float maxY = (Main.maxTilesY - 115) * 16f;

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
            Point GetLm(string key, string fallback) =>
                _biomeCoords.TryGetValue(key, out Point pt) ? pt : _biomeCoords[fallback];

            Point p0 = GetLm("surface_forest", "surface_forest");
            Point p1 = GetLm("savanna", "desert_sandstorm");
            if (p1 == p0) p1 = GetLm("desert_sandstorm", "surface_forest");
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
        float minX = 160f * 16f;
        float maxX = (Main.maxTilesX - 160) * 16f;
        float minY = 55f * 16f;
        float maxY = (Main.maxTilesY - 115) * 16f;

        // Deterministic progress t in [0, 1]:
        // - During Warmup: first 2/3 sweeps 0->1 along the route to pre-frame unvisited world sections
        //   and lazily load biome textures (eliminating Pass-0 cold-start bias between Vanilla and Adamantine),
        //   then last 1/3 settles cleanly at t=0 (start landmark).
        // - During Measure: traverses smoothly from t=0 to t=1.
        float t;
        if (_stage == HarnessStage.Measure)
        {
            t = Math.Clamp(_frameInStage / (float)Math.Max(1, _measureFrames - 1), 0f, 1f);
        }
        else if (_stage == HarnessStage.Warmup && _warmupFrames >= 30)
        {
            int sweepEnd = (_warmupFrames * 2) / 3;
            t = _frameInStage < sweepEnd
                ? Math.Clamp(_frameInStage / (float)Math.Max(1, sweepEnd - 1), 0f, 1f)
                : 0f;
        }
        else
        {
            t = 0f;
        }

        switch (spec.Motion)
        {
            case MotionProfile.DescentToHell:
            {
                Point start = _biomeCoords.TryGetValue("jungle", out Point j) ? j : _biomeCoords["surface_forest"];
                float startX = start.X * 16f;
                float startY = Math.Clamp(start.Y * 16f, minY, maxY - 1600f);
                float endY = maxY;
                float y = startY + (endY - startY) * t;
                // Gentle cavern weave (+/- 26 tiles) while dropping from Jungle surface to Hell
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
                    Vector2 a = _journeyPath[idx];
                    Vector2 b = _journeyPath[idx + 1];
                    return new Vector2(
                        Math.Clamp(a.X + (b.X - a.X) * frac, minX, maxX),
                        Math.Clamp(a.Y + (b.Y - a.Y) * frac, minY, maxY));
                }
                break;
            }

            case MotionProfile.MobileBossArena:
            {
                Point center = _biomeCoords["surface_forest"];
                float angle = t * MathF.PI * 8f; // 4 full kiting orbits over ~15s Measure window
                float ox = MathF.Sin(angle) * 840f;
                float oy = MathF.Sin(angle * 2f) * 240f - 120f;
                return new Vector2(
                    Math.Clamp(center.X * 16f + ox, minX, maxX),
                    Math.Clamp(center.Y * 16f + oy, minY, maxY));
            }
        }

        Point fb = _biomeCoords.TryGetValue(spec.BiomeKey, out Point p) ? p : _biomeCoords["surface_forest"];
        return new Vector2(Math.Clamp(fb.X * 16f, minX, maxX), Math.Clamp(fb.Y * 16f, minY, maxY));
    }

    private static void CompleteCurrentPass()
    {
        ScenarioSpec spec = _queue[_scenarioIdx];
        double[] sorted = new double[_measureFrames];
        Array.Copy(_dtSamples, sorted, _measureFrames);
        Array.Sort(sorted);

        double sum = 0.0;
        for (int i = 0; i < sorted.Length; i++)
            sum += sorted[i];

        double avgDt = sum / sorted.Length;
        double avgUpd = _updateCountAcc > 0 ? _updateTicksAcc * 1000.0 / (Stopwatch.Frequency * (double)_updateCountAcc) : 0.0;
        double avgDraw = _drawCountAcc > 0 ? _drawTicksAcc * 1000.0 / (Stopwatch.Frequency * (double)_drawCountAcc) : 0.0;

        long allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocBytesStart);
        double rssMb = 0.0;
        try
        {
            _selfProc?.Refresh();
            if (_selfProc is not null)
                rssMb = _selfProc.WorkingSet64 / (1024.0 * 1024.0);
        }
        catch { }

        var m = new PassMetrics
        {
            AvgDtMs = avgDt,
            Fps = avgDt > 0.0 ? 1000.0 / avgDt : 0.0,
            P50DtMs = sorted[sorted.Length / 2],
            P95DtMs = sorted[(int)(sorted.Length * 0.95)],
            P99DtMs = sorted[(int)(sorted.Length * 0.99)],
            MaxDtMs = sorted[^1],
            AvgUpdateMs = avgUpd,
            AvgDrawMs = avgDraw,
            AvgWorkMs = avgUpd + avgDraw,
            Spikes = _spikeCount,
            Gc0 = GC.CollectionCount(0) - _gc0Start,
            Gc1 = GC.CollectionCount(1) - _gc1Start,
            Gc2 = GC.CollectionCount(2) - _gc2Start,
            AllocKbPerFrame = _measureFrames > 0 ? allocDelta / (1024.0 * _measureFrames) : 0.0,
            GcHeapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0),
            RssMb = rssMb,
            ActiveNpcs = CountActiveNpcs(),
            ActiveProjs = CountActiveProjectiles(),
            BlurAvgUs = FastLightSystem.AvgBlurUs,
            SolidCulled = FastBlackSolidCullSystem.CulledTiles,
            WallCulled = FastAllocHooksSystem.WallCulled,
            SpatialSkips = SpatialGridSystem.DamageEmptySkips,
            SpatialFiltered = SpatialGridSystem.DamageFilteredScans,
            FnaEmptySkips = FastFnaBatchSystem.EmptyBatchSkips,
            TileVbZeroAlloc = FastFnaBatchSystem.ZeroAllocVertexBufferReads,
            FlameFieldSkips = FastModCompatSystem.FargoFlameFieldSkips,
            GovernorLevel = Math.Max(_peakGovernorLevel, FrameBudgetGovernorSystem.CurrentLevel),
        };

        // Visual parity backbuffer check on static scenes
        if (_captureVisualDiff && spec.StaticVisualParity)
        {
            CaptureOrCompareBackbuffer(spec, _passIdx == 0);
        }

        if (_passIdx == 0 && _passMode == "ab")
        {
            _currentResult!.Vanilla = m;
            _passIdx = 1;
            _stage = HarnessStage.SetupScenarioPass;
        }
        else
        {
            if (_passMode == "van")
                _currentResult!.Vanilla = m;
            else
                _currentResult!.Adamantine = m;
            _results.Add(_currentResult);
            double speedup = _passMode == "ab" && m.AvgWorkMs > 0.001 ? _currentResult.Vanilla.AvgWorkMs / m.AvgWorkMs : 1.0;
            Console.WriteLine(
                $"  => {spec.Id,-18} | Vanilla: work={_currentResult.Vanilla.AvgWorkMs:F2}ms ({_currentResult.Vanilla.Fps:F1} FPS) alloc={_currentResult.Vanilla.AllocKbPerFrame:F0}KB/f | " +
                $"Adamantine: work={m.AvgWorkMs:F2}ms ({m.Fps:F1} FPS) alloc={m.AllocKbPerFrame:F0}KB/f rss={m.RssMb:F0}MB gc={m.Gc0}/{m.Gc1}/{m.Gc2} | Speedup={speedup:F2}x | Spikes={_currentResult.Vanilla.Spikes}->{m.Spikes} | " +
                $"Trav(scarecrow={FastModCompatSystem.SpiritScarecrowOffscreenSkips}, texCache={FastModCompatSystem.CachedTextureAssetHits}, dryLiq={FastLiquidSystem.PrepareDrawDrySkips}/{FastLiquidSystem.PrepareDrawRuns})" +
                (_currentResult.HasVisualDiff ? $" | VisDiff: maxCh={_currentResult.MaxChannelDiff}, diffPx={_currentResult.DiffPixelPct:F2}%" : ""));

            _scenarioIdx++;
            _passIdx = _passMode == "adm" ? 1 : 0;
            if (_scenarioIdx < _queue.Count)
            {
                _stage = HarnessStage.SetupScenarioPass;
            }
            else
            {
                FinishAllScenarios();
            }
        }
    }

    private static void CaptureOrCompareBackbuffer(ScenarioSpec spec, bool isVanilla)
    {
        try
        {
            GraphicsDevice? gd = Main.graphics?.GraphicsDevice;
            if (gd is null)
                return;

            int w = gd.PresentationParameters.BackBufferWidth;
            int h = gd.PresentationParameters.BackBufferHeight;
            if (w <= 0 || h <= 0)
                return;

            var buf = new Color[w * h];
            gd.GetBackBufferData(buf);

            if (isVanilla)
            {
                _vanillaBackbuffer = buf;
                _vanillaBbW = w;
                _vanillaBbH = h;
                if (Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_SAVE_PNG") == "1")
                    SaveBackbufferPng(gd, buf, w, h, Path.Combine(_outDir, $"{spec.Id}_vanilla.png"));
                return;
            }

            if (_vanillaBackbuffer is null || _vanillaBbW != w || _vanillaBbH != h)
                return;

            int maxDiff = 0;
            int diffPixels = 0;
            bool savePng = Environment.GetEnvironmentVariable("ADAMANTINE_AUTOTEST_SAVE_PNG") == "1";
            Color[]? diffBuf = savePng ? new Color[buf.Length] : null;
            for (int i = 0; i < buf.Length; i++)
            {
                Color a = _vanillaBackbuffer[i];
                Color b = buf[i];
                int dr = Math.Abs(a.R - b.R);
                int dg = Math.Abs(a.G - b.G);
                int db = Math.Abs(a.B - b.B);
                int d = Math.Max(dr, Math.Max(dg, db));
                if (d > maxDiff) maxDiff = d;
                if (d > 2) diffPixels++;
                if (diffBuf is not null)
                    diffBuf[i] = d > 2 ? new Color(Math.Min(255, d * 4), 0, 255 - Math.Min(255, d * 4), 255) : new Color(b.R / 4, b.G / 4, b.B / 4, 255);
            }

            if (savePng && diffBuf is not null)
            {
                SaveBackbufferPng(gd, buf, w, h, Path.Combine(_outDir, $"{spec.Id}_adamantine.png"));
                if (diffPixels > 0)
                    SaveBackbufferPng(gd, diffBuf, w, h, Path.Combine(_outDir, $"{spec.Id}_diff.png"));
            }

            _currentResult!.HasVisualDiff = true;
            _currentResult.MaxChannelDiff = maxDiff;
            _currentResult.DiffPixelPct = 100.0 * diffPixels / buf.Length;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Adamantine AutoTest] Visual diff capture skipped for {spec.Id}: {ex.Message}");
        }
    }

    private static void SaveBackbufferPng(GraphicsDevice gd, Color[] pixels, int w, int h, string path)
    {
        try
        {
            Directory.CreateDirectory(_outDir);
            using var tex = new Texture2D(gd, w, h);
            tex.SetData(pixels);
            using var fs = File.Create(path);
            tex.SaveAsPng(fs, w, h);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Adamantine AutoTest] PNG save failed for {path}: {ex.Message}");
        }
    }

    private static void FinishAllScenarios()
    {
        _stage = HarnessStage.Done;
        AdamantineConfig.SetMasterEnabled(true);
        Main.mapFullscreen = false;
        Lighting.Mode = LightMode.Color;

        Directory.CreateDirectory(_outDir);
        string csvPath = Path.Combine(_outDir, "report.csv");
        string jsonPath = Path.Combine(_outDir, "report.json");

        var csv = new StringBuilder();
        csv.AppendLine("scenario,van_work_ms,adm_work_ms,work_speedup,van_fps,adm_fps,van_upd_ms,adm_upd_ms,van_draw_ms,adm_draw_ms,van_p50_ms,adm_p50_ms,van_p95_ms,adm_p95_ms,van_p99_ms,adm_p99_ms,van_max_ms,adm_max_ms,van_spikes,adm_spikes,van_alloc_kbf,adm_alloc_kbf,van_gc_mb,adm_gc_mb,van_rss_mb,adm_rss_mb,van_gc0,van_gc1,van_gc2,adm_gc0,adm_gc1,adm_gc2,adm_blur_us,adm_solid_cull,adm_wall_cull,adm_sp_skip,adm_sp_filt,adm_npcs,adm_projs,vis_max_ch,vis_diff_pct,adm_fna_skip,adm_tile_vb0,adm_flame_skip,adm_gov_lvl");

        var json = new StringBuilder();
        json.AppendLine("{");
        json.AppendLine($"  \"timestamp\": \"{DateTime.Now:O}\",");
        json.AppendLine($"  \"resolution\": \"{Main.screenWidth}x{Main.screenHeight}\",");
        json.AppendLine($"  \"warmupFrames\": {_warmupFrames},");
        json.AppendLine($"  \"measureFrames\": {_measureFrames},");
        json.AppendLine("  \"scenarios\": [");

        Console.WriteLine();
        Console.WriteLine("======================================================================================================");
        Console.WriteLine("  ADAMANTINE HEADLESS GPU A/B SUITE SUMMARY");
        Console.WriteLine("======================================================================================================");
        Console.WriteLine($"  {"Scenario",-18} | {"Van Work",-9} | {"Adm Work",-9} | {"Speedup",-7} | {"Van FPS",-7} | {"Adm FPS",-7} | {"Spikes",-9} | {"VisDiff",-12}");
        Console.WriteLine("------------------------------------------------------------------------------------------------------");

        for (int i = 0; i < _results.Count; i++)
        {
            ScenarioResult r = _results[i];
            double sp = r.Adamantine.AvgWorkMs > 0.001 ? r.Vanilla.AvgWorkMs / r.Adamantine.AvgWorkMs : 1.0;
            string vis = r.HasVisualDiff ? $"{r.MaxChannelDiff} ({r.DiffPixelPct:F1}%)" : "-";
            Console.WriteLine(
                $"  {r.Id,-18} | {r.Vanilla.AvgWorkMs,6:F2} ms | {r.Adamantine.AvgWorkMs,6:F2} ms | {sp,6:F2}x | {r.Vanilla.Fps,7:F1} | {r.Adamantine.Fps,7:F1} | {r.Vanilla.Spikes,3}->{r.Adamantine.Spikes,-4} | {vis,-12}");

            csv.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0},{1:F3},{2:F3},{3:F3},{4:F2},{5:F2},{6:F3},{7:F3},{8:F3},{9:F3},{10:F3},{11:F3},{12:F3},{13:F3},{14:F3},{15:F3},{16:F3},{17:F3},{18},{19},{20:F1},{21:F1},{22:F1},{23:F1},{24:F1},{25:F1},{26},{27},{28},{29},{30},{31},{32:F1},{33},{34},{35},{36},{37},{38},{39},{40:F3},{41},{42},{43},{44}",
                r.Id, r.Vanilla.AvgWorkMs, r.Adamantine.AvgWorkMs, sp,
                r.Vanilla.Fps, r.Adamantine.Fps,
                r.Vanilla.AvgUpdateMs, r.Adamantine.AvgUpdateMs,
                r.Vanilla.AvgDrawMs, r.Adamantine.AvgDrawMs,
                r.Vanilla.P50DtMs, r.Adamantine.P50DtMs,
                r.Vanilla.P95DtMs, r.Adamantine.P95DtMs,
                r.Vanilla.P99DtMs, r.Adamantine.P99DtMs,
                r.Vanilla.MaxDtMs, r.Adamantine.MaxDtMs,
                r.Vanilla.Spikes, r.Adamantine.Spikes,
                r.Vanilla.AllocKbPerFrame, r.Adamantine.AllocKbPerFrame,
                r.Vanilla.GcHeapMb, r.Adamantine.GcHeapMb,
                r.Vanilla.RssMb, r.Adamantine.RssMb,
                r.Vanilla.Gc0, r.Vanilla.Gc1, r.Vanilla.Gc2,
                r.Adamantine.Gc0, r.Adamantine.Gc1, r.Adamantine.Gc2,
                r.Adamantine.BlurAvgUs, r.Adamantine.SolidCulled, r.Adamantine.WallCulled,
                r.Adamantine.SpatialSkips, r.Adamantine.SpatialFiltered,
                r.Adamantine.ActiveNpcs, r.Adamantine.ActiveProjs,
                r.HasVisualDiff ? r.MaxChannelDiff : -1,
                r.HasVisualDiff ? r.DiffPixelPct : -1.0,
                r.Adamantine.FnaEmptySkips,
                r.Adamantine.TileVbZeroAlloc,
                r.Adamantine.FlameFieldSkips,
                r.Adamantine.GovernorLevel));

            string comma = i + 1 < _results.Count ? "," : "";
            json.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "    {{ \"id\": \"{0}\", \"vanWorkMs\": {1:F3}, \"admWorkMs\": {2:F3}, \"speedup\": {3:F3}, \"vanFps\": {4:F2}, \"admFps\": {5:F2}, \"vanUpdMs\": {6:F3}, \"admUpdMs\": {7:F3}, \"vanDrawMs\": {8:F3}, \"admDrawMs\": {9:F3}, \"vanP99Ms\": {10:F3}, \"admP99Ms\": {11:F3}, \"vanSpikes\": {12}, \"admSpikes\": {13}, \"vanAllocKbF\": {14:F1}, \"admAllocKbF\": {15:F1}, \"vanGcMb\": {16:F1}, \"admGcMb\": {17:F1}, \"vanRssMb\": {18:F1}, \"admRssMb\": {19:F1}, \"npcs\": {20}, \"projs\": {21}, \"visMaxCh\": {22}, \"visDiffPct\": {23:F3}, \"fnaEmptySkips\": {24}, \"tileVbZeroAlloc\": {25}, \"flameFieldSkips\": {26}, \"govLevel\": {27} }}{28}",
                r.Id, r.Vanilla.AvgWorkMs, r.Adamantine.AvgWorkMs, sp,
                r.Vanilla.Fps, r.Adamantine.Fps,
                r.Vanilla.AvgUpdateMs, r.Adamantine.AvgUpdateMs,
                r.Vanilla.AvgDrawMs, r.Adamantine.AvgDrawMs,
                r.Vanilla.P99DtMs, r.Adamantine.P99DtMs,
                r.Vanilla.Spikes, r.Adamantine.Spikes,
                r.Vanilla.AllocKbPerFrame, r.Adamantine.AllocKbPerFrame,
                r.Vanilla.GcHeapMb, r.Adamantine.GcHeapMb,
                r.Vanilla.RssMb, r.Adamantine.RssMb,
                r.Adamantine.ActiveNpcs, r.Adamantine.ActiveProjs,
                r.HasVisualDiff ? r.MaxChannelDiff : -1,
                r.HasVisualDiff ? r.DiffPixelPct : -1.0,
                r.Adamantine.FnaEmptySkips,
                r.Adamantine.TileVbZeroAlloc,
                r.Adamantine.FlameFieldSkips,
                r.Adamantine.GovernorLevel,
                comma));
        }

        json.AppendLine("  ]");
        json.AppendLine("}");

        File.WriteAllText(csvPath, csv.ToString());
        File.WriteAllText(jsonPath, json.ToString());
        Console.WriteLine("======================================================================================================");
        Console.WriteLine($"[Adamantine AutoTest] Saved reports -> {csvPath} & {jsonPath}");
        Console.WriteLine("[Adamantine AutoTest] ALL SCENARIOS COMPLETED CLEANLY.");

        EngineHost.Shutdown();
        Environment.Exit(0);
    }

    private static void ClearAllEntities()
    {
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            if (Main.npc[i] is not null)
                Main.npc[i].active = false;
        }
        for (int i = 0; i < Main.maxProjectiles; i++)
        {
            if (Main.projectile[i] is not null)
                Main.projectile[i].active = false;
        }
        for (int i = 0; i < Main.maxDust; i++)
        {
            if (Main.dust[i] is not null)
                Main.dust[i].active = false;
        }
        for (int i = 0; i < Main.maxGore; i++)
        {
            if (Main.gore[i] is not null)
                Main.gore[i].active = false;
        }
        for (int i = 0; i < Main.maxItems; i++)
        {
            if (Main.item[i] is not null)
                Main.item[i].active = false;
        }
        for (int i = 0; i < Main.maxCombatText; i++)
        {
            if (Main.combatText[i] is not null)
                Main.combatText[i].active = false;
        }
    }

    private static void SpawnModpackBosses(Vector2 center)
    {
        var spawned = new List<string>();
        var src = Entity.GetSource_NaturalSpawn();
        string[] fargoNames = { "TrojanSquirrel", "CursedCoffin", "DeviBoss", "BanishedBaron", "Lifelight" };
        if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? fargo))
        {
            for (int i = 0; i < fargoNames.Length; i++)
            {
                if (fargo.TryFind<ModNPC>(fargoNames[i], out ModNPC? mn))
                {
                    float ang = (float)(i * (2.0 * Math.PI / fargoNames.Length));
                    int sx = (int)(center.X + MathF.Cos(ang) * 340f);
                    int sy = (int)(center.Y + MathF.Sin(ang) * 200f - 140f);
                    NPC.NewNPC(src, sx, sy, mn.Type);
                    spawned.Add(fargoNames[i]);
                    if (spawned.Count >= 3)
                        break;
                }
            }
        }
        if (spawned.Count == 0)
            SpawnBosses(3, center);
    }

    private static void SpawnBosses(int count, Vector2 center)
    {
        if (count <= 0)
            return;

        int[] roster =
        {
            NPCID.EyeofCthulhu,
            NPCID.SkeletronPrime,
            NPCID.HallowBoss,
            NPCID.Retinazer,
            NPCID.Spazmatism,
            NPCID.TheDestroyer,
            NPCID.Plantera,
            NPCID.QueenBee,
            NPCID.DukeFishron,
            NPCID.Deerclops,
            NPCID.BrainofCthulhu,
            NPCID.SkeletronHead,
            NPCID.QueenSlimeBoss,
            NPCID.KingSlime,
            NPCID.HallowBoss,
        };

        var src = Entity.GetSource_NaturalSpawn();
        int n = Math.Min(count, roster.Length);
        for (int i = 0; i < n; i++)
        {
            float ang = (float)(i * (2.0 * Math.PI / n));
            int sx = (int)(center.X + MathF.Cos(ang) * 320f);
            int sy = (int)(center.Y + MathF.Sin(ang) * 220f - 140f);
            NPC.NewNPC(src, sx, sy, roster[i]);
        }
    }

    private static void MaintainExtraMobs(ScenarioSpec spec, Vector2 center)
    {
        int active = CountActiveNpcs();
        int need = Math.Min(30, spec.ExtraMobTarget - active);
        if (need <= 0)
            return;

        short[] pool = spec.BloodMoon
            ? new[] { NPCID.BloodZombie, NPCID.Drippler, NPCID.Zombie, NPCID.DemonEye }
            : spec.GoblinInvasion
                ? new[] { NPCID.GoblinPeon, NPCID.GoblinWarrior, NPCID.GoblinSorcerer, NPCID.GoblinArcher }
                : spec.PirateInvasion
                    ? new[] { NPCID.PirateDeckhand, NPCID.PirateCorsair, NPCID.PirateDeadeye, NPCID.PirateCrossbower }
                    : spec.MartianInvasion
                        ? new[] { NPCID.BrainScrambler, NPCID.RayGunner, NPCID.MartianEngineer, NPCID.GrayGrunt }
                        : spec.FrostMoon
                            ? new[] { NPCID.PresentMimic, NPCID.Flocko, NPCID.ElfArcher, NPCID.GingerbreadMan }
                            : spec.PumpkinMoon
                                ? new[] { NPCID.Scarecrow1, NPCID.Splinterling, NPCID.Hellhound, NPCID.Poltergeist }
                                : spec.LunarPillars
                                    ? new[] { NPCID.SolarCorite, NPCID.VortexHornet, NPCID.NebulaBrain, NPCID.StardustCellBig }
                                    : new[] { NPCID.Reaper, NPCID.SwampThing, NPCID.Vampire, NPCID.Eyezor };

        var src = Entity.GetSource_NaturalSpawn();
        for (int i = 0; i < need; i++)
        {
            int sx = (int)center.X + _rng.Next(-700, 700);
            int sy = (int)center.Y + _rng.Next(-280, 120);
            NPC.NewNPC(src, sx, sy, pool[i % pool.Length]);
        }
    }

    private static int CountActiveNpcs()
    {
        int c = 0;
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            if (Main.npc[i]?.active == true)
                c++;
        }
        return c;
    }

    private static int CountActiveProjectiles()
    {
        int c = 0;
        for (int i = 0; i < Main.maxProjectiles; i++)
        {
            if (Main.projectile[i]?.active == true)
                c++;
        }
        return c;
    }
}

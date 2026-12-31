#nullable enable
using System;
using System.Diagnostics;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Always-on zero-alloc frametime &amp; frame-work monitor (120 frames, ~20 ns/frame) + optional
/// Dynamic Frame-Budget Governor (Pillar 3).
///
/// Key design invariant:
/// - The governor evaluates **real CPU+GPU frame work time** (`workMs = updateMs + drawMs`),
///   measured via native `Main.OnPreDraw` + `PostDrawInterface` + `Pre/PostUpdate` (zero MonoMod detours).
/// - Because `workMs` excludes VSync / SwapBuffers idle wait, a smooth 60 Hz VSync display
///   (`dtMs = 16.67ms`, `workMs = 5ms`) stays strictly at Level 0 (zero overrides) and always
///   de-escalates cleanly back to Level 0 after spikes on 60/75/120/144/240 Hz monitors alike.
/// - Simultaneously maintains a 120-frame presented `dtMs` ring buffer for live FPS / P50 / P95 / P99 / Spikes.
/// </summary>
public sealed class FrameBudgetGovernorSystem : ModSystem
{
    internal const int RingCapacity = 120;
    internal const int EscalateFramesRequired = 15;
    internal const int DeescalateFramesRequired = 45;
    internal const double SpikeThresholdMs = 20.0;
    private const double MaxSampleDtMs = 250.0; // Ignore alt-tab / loading stalls

    internal readonly struct FrametimeSnapshot
    {
        public readonly int SampleCount;
        public readonly double AvgMs;
        public readonly double AvgWorkMs;
        public readonly double LiveFps;
        public readonly double P50Ms;
        public readonly double P95Ms;
        public readonly double P99Ms;
        public readonly double MaxMs;
        public readonly int SpikesOver20Ms;
        public readonly double EmaMs;
        public readonly int GovernorLevel;

        public FrametimeSnapshot(
            int sampleCount,
            double avgMs,
            double avgWorkMs,
            double p50Ms,
            double p95Ms,
            double p99Ms,
            double maxMs,
            int spikesOver20Ms,
            double emaMs,
            int governorLevel)
        {
            SampleCount = sampleCount;
            AvgMs = avgMs;
            AvgWorkMs = avgWorkMs;
            LiveFps = avgMs > 0.001 ? 1000.0 / avgMs : 0.0;
            P50Ms = p50Ms;
            P95Ms = p95Ms;
            P99Ms = p99Ms;
            MaxMs = maxMs;
            SpikesOver20Ms = spikesOver20Ms;
            EmaMs = emaMs;
            GovernorLevel = governorLevel;
        }
    }

    private static readonly float[] RingDtMs = new float[RingCapacity];
    private static readonly float[] RingWorkMs = new float[RingCapacity];
    private static readonly float[] SortScratch = new float[RingCapacity];
    private static int _ringHead;
    private static int _ringCount;
    private static long _lastFrameTs;
    private static long _updStartTs;
    private static long _drawStartTs;
    private static double _pendingUpdateMs;
    private static double _emaWorkMs;
    private static int _aboveStreak;
    private static int _belowStreak;
    private static int _level;
    private static bool _preDrawAttached;

    // Telemetry
    internal static int CurrentLevel => _level;
    internal static double CurrentEmaMs => _emaWorkMs;
    internal static long Level1Frames { get; private set; }
    internal static long Level2Frames { get; private set; }
    internal static long TotalEscalations { get; private set; }

    // Effective overrides read by kernels (strictly neutral at Level 0 or Master OFF)
    internal static int MinMiniMapInterval =>
        AdamantineConfig.FrameBudgetGovernorEnabled && _level >= 2 ? 12 :
        AdamantineConfig.FrameBudgetGovernorEnabled && _level == 1 ? 8 : 1;

    internal static int MinMetricsInterval =>
        AdamantineConfig.FrameBudgetGovernorEnabled && _level >= 2 ? 6 :
        AdamantineConfig.FrameBudgetGovernorEnabled && _level == 1 ? 4 : 1;

    internal static bool ForceSixHzLiquid =>
        AdamantineConfig.FrameBudgetGovernorEnabled && _level >= 2;

    internal static bool SuppressRainDraw =>
        AdamantineConfig.FrameBudgetGovernorEnabled && _level >= 2;

    internal static int MaxCosmeticDustCap =>
        AdamantineConfig.FrameBudgetGovernorEnabled && _level >= 2 ? 600 :
        AdamantineConfig.FrameBudgetGovernorEnabled && _level == 1 ? 1200 : 0; // 0 = no override

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetState();
        if (!_preDrawAttached)
        {
            Main.OnPreDraw += OnPreDrawStamp;
            _preDrawAttached = true;
        }
    }

    public override void OnWorldUnload()
    {
        ResetState();
    }

    public override void Unload()
    {
        if (!Main.dedServ && _preDrawAttached)
        {
            Main.OnPreDraw -= OnPreDrawStamp;
            _preDrawAttached = false;
        }
        ResetState();
    }

    internal static void ResetState()
    {
        Array.Clear(RingDtMs);
        Array.Clear(RingWorkMs);
        Array.Clear(SortScratch);
        _ringHead = 0;
        _ringCount = 0;
        _lastFrameTs = 0;
        _updStartTs = 0;
        _drawStartTs = 0;
        _pendingUpdateMs = 0.0;
        _emaWorkMs = 0.0;
        _aboveStreak = 0;
        _belowStreak = 0;
        _level = 0;
        Level1Frames = 0;
        Level2Frames = 0;
        TotalEscalations = 0;
    }

    internal static void SyncMasterState(bool enabled)
    {
        if (!enabled)
        {
            _level = 0;
            _aboveStreak = 0;
            _belowStreak = 0;
        }
    }

    private static void OnPreDrawStamp(GameTime gameTime)
    {
        _drawStartTs = Stopwatch.GetTimestamp();
    }

    public override void PreUpdateEntities()
    {
        if (!Main.dedServ)
            _updStartTs = Stopwatch.GetTimestamp();
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || _updStartTs == 0)
            return;

        double ms = (Stopwatch.GetTimestamp() - _updStartTs) * 1000.0 / Stopwatch.Frequency;
        _updStartTs = 0;
        if (ms > 0.0 && ms <= MaxSampleDtMs)
            _pendingUpdateMs = Math.Min(_pendingUpdateMs + ms, MaxSampleDtMs);
    }

    /// <summary>
    /// Pure deterministic hysteresis step operating on VSync-free frame work time (unit-tested in HeadlessTestSuite).
    /// Level 0 -> 1 when emaWorkMs > targetMs for EscalateFramesRequired consecutive frames.
    /// Level 1 -> 2 when emaWorkMs > targetMs * 1.25 for EscalateFramesRequired consecutive frames.
    /// Level N -> N-1 when emaWorkMs < targetMs * 0.80 for DeescalateFramesRequired consecutive frames.
    /// </summary>
    internal static int ComputeNextState(
        int currentLevel,
        double sampleWorkMs,
        double targetBudgetMs,
        ref double emaMs,
        ref int aboveStreak,
        ref int belowStreak)
    {
        if (sampleWorkMs <= 0.0 || double.IsNaN(sampleWorkMs) || double.IsInfinity(sampleWorkMs))
            return currentLevel;

        double target = Math.Clamp(targetBudgetMs, 8.0, 25.0);
        emaMs = emaMs <= 0.0 ? sampleWorkMs : (emaMs * 0.85 + sampleWorkMs * 0.15);

        double escalateThreshold = currentLevel == 0 ? target : target * 1.25;
        double deescalateThreshold = target * 0.80;

        if (currentLevel < 2 && emaMs > escalateThreshold)
        {
            aboveStreak++;
            belowStreak = 0;
            if (aboveStreak >= EscalateFramesRequired)
            {
                aboveStreak = 0;
                return currentLevel + 1;
            }
        }
        else if (currentLevel > 0 && emaMs < deescalateThreshold)
        {
            belowStreak++;
            aboveStreak = 0;
            if (belowStreak >= DeescalateFramesRequired)
            {
                belowStreak = 0;
                return currentLevel - 1;
            }
        }
        else
        {
            aboveStreak = 0;
            belowStreak = 0;
        }

        return currentLevel;
    }

    public override void PostDrawInterface(SpriteBatch spriteBatch)
    {
        if (Main.dedServ)
            return;

        long now = Stopwatch.GetTimestamp();
        if (Main.gameMenu || Main.gamePaused)
        {
            _lastFrameTs = now;
            _drawStartTs = 0;
            _pendingUpdateMs = 0.0;
            if (_level != 0)
            {
                _level = 0;
                _aboveStreak = 0;
                _belowStreak = 0;
            }
            return;
        }

        long prev = _lastFrameTs;
        _lastFrameTs = now;

        double drawMs = _drawStartTs != 0
            ? (now - _drawStartTs) * 1000.0 / Stopwatch.Frequency
            : 0.0;
        _drawStartTs = 0;
        double updMs = _pendingUpdateMs;
        _pendingUpdateMs = 0.0;

        if (prev == 0)
            return;

        double dtMs = (now - prev) * 1000.0 / Stopwatch.Frequency;
        if (dtMs <= 0.0 || dtMs > MaxSampleDtMs)
            return;

        // VSync-free active work time (clamped to dtMs to guard against clock/GC edge cases).
        double workMs = drawMs > 0.0 ? Math.Min(updMs + drawMs, dtMs) : dtMs;
        if (workMs <= 0.0 || workMs > MaxSampleDtMs)
            return;

        RingDtMs[_ringHead] = (float)dtMs;
        RingWorkMs[_ringHead] = (float)workMs;
        _ringHead = (_ringHead + 1) % RingCapacity;
        if (_ringCount < RingCapacity)
            _ringCount++;

        if (!AdamantineConfig.FrameBudgetGovernorEnabled)
        {
            _emaWorkMs = _emaWorkMs <= 0.0 ? workMs : (_emaWorkMs * 0.85 + workMs * 0.15);
            if (_level != 0)
            {
                _level = 0;
                _aboveStreak = 0;
                _belowStreak = 0;
            }
            return;
        }

        float target = AdamantineConfig.TargetFrameBudgetMsCached;
        int prevLevel = _level;
        _level = ComputeNextState(prevLevel, workMs, target, ref _emaWorkMs, ref _aboveStreak, ref _belowStreak);
        if (_level > prevLevel)
            TotalEscalations++;

        if (_level == 1)
            Level1Frames++;
        else if (_level >= 2)
            Level2Frames++;
    }

    internal static FrametimeSnapshot GetSnapshot()
    {
        int n = _ringCount;
        if (n <= 0)
            return new FrametimeSnapshot(0, 0, 0, 0, 0, 0, 0, 0, _emaWorkMs, _level);

        double sumDt = 0.0;
        double sumWork = 0.0;
        int spikes = 0;
        for (int i = 0; i < n; i++)
        {
            float v = RingDtMs[i];
            SortScratch[i] = v;
            sumDt += v;
            sumWork += RingWorkMs[i];
            if (v > SpikeThresholdMs)
                spikes++;
        }

        Array.Sort(SortScratch, 0, n);
        double avgDt = sumDt / n;
        double avgWork = sumWork / n;
        double p50 = SortScratch[(n - 1) * 50 / 100];
        double p95 = SortScratch[(n - 1) * 95 / 100];
        double p99 = SortScratch[(n - 1) * 99 / 100];
        double max = SortScratch[n - 1];
        return new FrametimeSnapshot(n, avgDt, avgWork, p50, p95, p99, max, spikes, _emaWorkMs, _level);
    }
}

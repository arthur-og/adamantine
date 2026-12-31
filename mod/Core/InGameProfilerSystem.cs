#nullable enable
using System;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// On-demand in-process profiler (<c>/adamantine profile [frames]</c>) that works inside
/// Steam's pressure-vessel sandbox and on Windows/macOS with zero external tools.
/// Uses ModSystem Pre/PostUpdate hooks (zero per-entity detours) and dynamically attaches
/// On_Main render hooks only while actively sampling, detaching automatically on completion.
/// </summary>
public sealed class InGameProfilerSystem : ModSystem
{
    private static bool _active;
    private static bool _renderHooksAttached;
    private static int _targetFrames;
    private static int _framesCaptured;
    private static int _ticksCaptured;

    // Update phase accumulators (Stopwatch ticks)
    private static long _tWorldStart, _tWorldTotal;
    private static long _tPlayersStart, _tPlayersTotal;
    private static long _tNpcsStart, _tNpcsTotal;
    private static long _tGoresStart, _tGoresTotal;
    private static long _tProjsStart, _tProjsTotal;
    private static long _tItemsStart, _tItemsTotal;
    private static long _tDustsStart, _tDustsTotal;

    // Render phase accumulators (Stopwatch ticks)
    private static long _tDrawNpcsTotal;
    private static long _tDrawProjsTotal;
    private static long _tDrawDustTotal;
    private static long _tDrawUiTotal;
    private static long _tDrawMapTotal;
    private static long _tDrawFrameTotal;
    private static int _gc0Start, _gc1Start, _gc2Start;
    private static long _allocBytesStart;
    private static long _fnaEmptySkipStart;

    internal static bool IsActive => _active;

    public override void Load()
    {
        _active = false;
        _renderHooksAttached = false;
        ResetAccumulators();
    }

    public override void OnWorldUnload()
    {
        if (_active)
        {
            _active = false;
            DetachRenderHooksDeferred();
        }
    }

    public override void Unload()
    {
        _active = false;
        if (_renderHooksAttached)
        {
            On_Main.DrawNPCs -= OnDrawNPCs;
            On_Main.DrawProjectiles -= OnDrawProjectiles;
            On_Main.DrawDust -= OnDrawDust;
            On_Main.DrawInterface -= OnDrawInterface;
            On_Main.DrawMap -= OnDrawMap;
            On_Main.DoDraw -= OnDoDraw;
            _renderHooksAttached = false;
        }
    }

    internal static bool Start(int frames)
    {
        if (Main.dedServ || _active)
            return false;

        _targetFrames = Math.Clamp(frames, 60, 1800);
        ResetAccumulators();
        _gc0Start = GC.CollectionCount(0);
        _gc1Start = GC.CollectionCount(1);
        _gc2Start = GC.CollectionCount(2);
        _allocBytesStart = GC.GetTotalAllocatedBytes(false);
        _fnaEmptySkipStart = FastFnaBatchSystem.EmptyBatchSkips;
        _active = true;

        if (!_renderHooksAttached)
        {
            On_Main.DrawNPCs += OnDrawNPCs;
            On_Main.DrawProjectiles += OnDrawProjectiles;
            On_Main.DrawDust += OnDrawDust;
            On_Main.DrawInterface += OnDrawInterface;
            On_Main.DrawMap += OnDrawMap;
            On_Main.DoDraw += OnDoDraw;
            _renderHooksAttached = true;
        }
        return true;
    }

    private static void ResetAccumulators()
    {
        _framesCaptured = 0;
        _ticksCaptured = 0;
        _tWorldStart = _tWorldTotal = 0;
        _tPlayersStart = _tPlayersTotal = 0;
        _tNpcsStart = _tNpcsTotal = 0;
        _tGoresStart = _tGoresTotal = 0;
        _tProjsStart = _tProjsTotal = 0;
        _tItemsStart = _tItemsTotal = 0;
        _tDustsStart = _tDustsTotal = 0;
        _tDrawNpcsTotal = 0;
        _tDrawProjsTotal = 0;
        _tDrawDustTotal = 0;
        _tDrawUiTotal = 0;
        _tDrawMapTotal = 0;
        _tDrawFrameTotal = 0;
    }

    private static void DetachRenderHooksDeferred()
    {
        if (!_renderHooksAttached)
            return;

        Main.QueueMainThreadAction(static () =>
        {
            if (_renderHooksAttached && !_active)
            {
                On_Main.DrawNPCs -= OnDrawNPCs;
                On_Main.DrawProjectiles -= OnDrawProjectiles;
                On_Main.DrawDust -= OnDrawDust;
                On_Main.DrawInterface -= OnDrawInterface;
                On_Main.DrawMap -= OnDrawMap;
                On_Main.DoDraw -= OnDoDraw;
                _renderHooksAttached = false;
            }
        });
    }

    // --- Update phases (zero per-entity overhead; single bool check when inactive) ---
    public override void PreUpdateEntities() { if (_active) _tWorldStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateEverything() { if (_active && _tWorldStart != 0) _tWorldTotal += Stopwatch.GetTimestamp() - _tWorldStart; }

    public override void PreUpdatePlayers() { if (_active) _tPlayersStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdatePlayers() { if (_active && _tPlayersStart != 0) _tPlayersTotal += Stopwatch.GetTimestamp() - _tPlayersStart; }

    public override void PreUpdateNPCs() { if (_active) _tNpcsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateNPCs() { if (_active && _tNpcsStart != 0) _tNpcsTotal += Stopwatch.GetTimestamp() - _tNpcsStart; }

    public override void PreUpdateGores() { if (_active) _tGoresStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateGores() { if (_active && _tGoresStart != 0) _tGoresTotal += Stopwatch.GetTimestamp() - _tGoresStart; }

    public override void PreUpdateProjectiles() { if (_active) _tProjsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateProjectiles() { if (_active && _tProjsStart != 0) _tProjsTotal += Stopwatch.GetTimestamp() - _tProjsStart; }

    public override void PreUpdateItems() { if (_active) _tItemsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateItems() { if (_active && _tItemsStart != 0) _tItemsTotal += Stopwatch.GetTimestamp() - _tItemsStart; }

    public override void PreUpdateDusts() { if (_active) _tDustsStart = Stopwatch.GetTimestamp(); }
    public override void PostUpdateDusts()
    {
        if (_active && _tDustsStart != 0)
        {
            _tDustsTotal += Stopwatch.GetTimestamp() - _tDustsStart;
            _ticksCaptured++;
        }
    }

    // --- Render phases (only attached while _active == true) ---
    private static void OnDrawNPCs(On_Main.orig_DrawNPCs orig, Main self, bool behindTiles)
    {
        if (!_active) { orig(self, behindTiles); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, behindTiles);
        _tDrawNpcsTotal += Stopwatch.GetTimestamp() - t0;
    }

    private static void OnDrawProjectiles(On_Main.orig_DrawProjectiles orig, Main self)
    {
        if (!_active) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        _tDrawProjsTotal += Stopwatch.GetTimestamp() - t0;
    }

    private static void OnDrawDust(On_Main.orig_DrawDust orig, Main self)
    {
        if (!_active) { orig(self); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self);
        _tDrawDustTotal += Stopwatch.GetTimestamp() - t0;
    }

    private static void OnDrawInterface(On_Main.orig_DrawInterface orig, Main self, GameTime gameTime)
    {
        if (!_active) { orig(self, gameTime); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        _tDrawUiTotal += Stopwatch.GetTimestamp() - t0;
    }

    private static void OnDrawMap(On_Main.orig_DrawMap orig, Main self, GameTime gameTime)
    {
        if (!_active) { orig(self, gameTime); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        _tDrawMapTotal += Stopwatch.GetTimestamp() - t0;
    }

    private static void OnDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
    {
        if (!_active) { orig(self, gameTime); return; }
        long t0 = Stopwatch.GetTimestamp();
        orig(self, gameTime);
        _tDrawFrameTotal += Stopwatch.GetTimestamp() - t0;

        if (++_framesCaptured >= _targetFrames)
        {
            FinishReport();
        }
    }

    internal static double TicksToAvgMs(long swTicks, int count, long freq) =>
        count > 0 && freq > 0 ? swTicks * 1000.0 / (freq * (double)count) : 0.0;

    private static void FinishReport()
    {
        _active = false;
        DetachRenderHooksDeferred();

        long freq = Stopwatch.Frequency;
        int f = Math.Max(1, _framesCaptured);
        int t = Math.Max(1, _ticksCaptured);

        double uWorld = TicksToAvgMs(_tWorldTotal, t, freq);
        double uProjs = TicksToAvgMs(_tProjsTotal, t, freq);
        double uNpcs = TicksToAvgMs(_tNpcsTotal, t, freq);
        double uDusts = TicksToAvgMs(_tDustsTotal, t, freq);
        double uPlayers = TicksToAvgMs(_tPlayersTotal, t, freq);
        double uGores = TicksToAvgMs(_tGoresTotal, t, freq);
        double uItems = TicksToAvgMs(_tItemsTotal, t, freq);
        double uOther = Math.Max(0.0, uWorld - (uProjs + uNpcs + uDusts + uPlayers + uGores + uItems));

        double dFrame = TicksToAvgMs(_tDrawFrameTotal, f, freq);
        double dNpcs = TicksToAvgMs(_tDrawNpcsTotal, f, freq);
        double dProjs = TicksToAvgMs(_tDrawProjsTotal, f, freq);
        double dDust = TicksToAvgMs(_tDrawDustTotal, f, freq);
        double dUi = TicksToAvgMs(_tDrawUiTotal, f, freq);
        double dMap = TicksToAvgMs(_tDrawMapTotal, f, freq);

        int gc0 = GC.CollectionCount(0) - _gc0Start;
        int gc1 = GC.CollectionCount(1) - _gc1Start;
        int gc2 = GC.CollectionCount(2) - _gc2Start;
        double allocKbPerFrame = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocBytesStart) / (1024.0 * f);
        long fnaSkips = FastFnaBatchSystem.EmptyBatchSkips - _fnaEmptySkipStart;

        string line1 = $"[Adamantine Profile {f}f/{t}t] Update avg(ms): World={uWorld:F2} | Projs={uProjs:F2} | NPCs={uNpcs:F2} | Players={uPlayers:F2} | Dust={uDusts:F2} | Gore={uGores:F2} | Items={uItems:F2} | Other={uOther:F2}";
        string line2 = $"[Adamantine Profile {f}f/{t}t] Draw avg(ms): DoDraw={dFrame:F2} | DrawNPCs={dNpcs:F2} | DrawProjs={dProjs:F2} | DrawDust={dDust:F2} | DrawUI={dUi:F2} (Map={dMap:F2}) | GC={gc0}/{gc1}/{gc2} alloc={allocKbPerFrame:F1}KB/f | FnaSkip={fnaSkips} | Gov=L{FrameBudgetGovernorSystem.CurrentLevel}";

        Adamantine.Instance?.Logger.Info(line1);
        Adamantine.Instance?.Logger.Info(line2);
        if (!Main.gameMenu)
        {
            Main.NewText(line1, Color.LightCyan);
            Main.NewText(line2, Color.LightGreen);
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Events;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.Utilities;

namespace Adamantine.Core;

/// <summary>
/// Eliminates remaining per-frame / per-tick heap allocations across vanilla Terraria rendering
/// and weather loops using strict in-place IL mutations (zero EmitDelegate trampolines, zero
/// instruction removals, every branch label preserved):
/// - TileDrawing.Draw: eliminates 2x new Stopwatch() per frame (solid + non-solid passes).
/// - WallDrawing.DrawWalls: eliminates 1x new Stopwatch() per frame.
/// - Main.DoDraw: eliminates 2x new Stopwatch() per frame.
/// - Main.DrawInterface: eliminates 1x new List&lt;GameInterfaceLayer&gt;() copy per frame.
/// - Sandstorm.EmitDust: eliminates 1x new WeightedRandom&lt;Color&gt;() per tick during sandstorms.
/// Safe alongside CalamityMod (uses TryGotoNext and degrades cleanly to no-op if signature shifts).
/// </summary>
public sealed class FastAllocHooksSystem : ModSystem
{
    private static ILHook? _tileDrawHook;
    private static ILHook? _wallDrawHook;
    private static ILHook? _doDrawHook;
    private static ILHook? _drawInterfaceHook;
    private static ILHook? _sandstormHook;

    private static Stopwatch? _tileDrawSw = new Stopwatch();
    private static Stopwatch? _wallDrawSw = new Stopwatch();
    private static Stopwatch? _doDrawSw1 = new Stopwatch();
    private static Stopwatch? _doDrawSw2 = new Stopwatch();
    private static List<GameInterfaceLayer>? _uiLayers = new List<GameInterfaceLayer>(64);
    private static WeightedRandom<Color>? _sandstormColors;

    private static readonly MethodInfo? RestartTileSwMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(RestartTileDrawStopwatch), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? RestartWallSwMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(RestartWallDrawStopwatch), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? RestartDoDrawSw1Method =
        typeof(FastAllocHooksSystem).GetMethod(nameof(RestartDoDrawStopwatch1), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? RestartDoDrawSw2Method =
        typeof(FastAllocHooksSystem).GetMethod(nameof(RestartDoDrawStopwatch2), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ReuseUiLayersMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(GetReusedInterfaceLayers), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ResetSandstormColorsMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(GetClearedSandstormColors), BindingFlags.Static | BindingFlags.Public);

    internal static int PatchedCount { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _tileDrawSw ??= new Stopwatch();
        _wallDrawSw ??= new Stopwatch();
        _doDrawSw1 ??= new Stopwatch();
        _doDrawSw2 ??= new Stopwatch();
        _uiLayers ??= new List<GameInterfaceLayer>(64);
        _sandstormColors = null; // Created lazily on Main Thread so it binds the Main Thread's Main.rand
        PatchedCount = 0;

        TryHook(
            typeof(TileDrawing).GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public),
            il => { if (PatchTileDrawStopwatch(il)) PatchedCount++; },
            out _tileDrawHook,
            "TileDrawing.Draw");

        TryHook(
            typeof(WallDrawing).GetMethod("DrawWalls", BindingFlags.Instance | BindingFlags.Public),
            il => { if (PatchWallDrawStopwatch(il)) PatchedCount++; },
            out _wallDrawHook,
            "WallDrawing.DrawWalls");

        TryHook(
            typeof(Main).GetMethod("DoDraw", BindingFlags.Instance | BindingFlags.NonPublic),
            il => { PatchedCount += PatchDoDrawStopwatches(il); },
            out _doDrawHook,
            "Main.DoDraw");

        TryHook(
            typeof(Main).GetMethod("DrawInterface", BindingFlags.Instance | BindingFlags.NonPublic),
            il => { if (PatchDrawInterfaceList(il)) PatchedCount++; },
            out _drawInterfaceHook,
            "Main.DrawInterface");

        TryHook(
            typeof(Sandstorm).GetMethod("EmitDust", BindingFlags.Static | BindingFlags.Public),
            il => { if (PatchSandstormEmitDust(il)) PatchedCount++; },
            out _sandstormHook,
            "Sandstorm.EmitDust");
    }

    public override void Unload()
    {
        _tileDrawHook?.Dispose();
        _tileDrawHook = null;
        _wallDrawHook?.Dispose();
        _wallDrawHook = null;
        _doDrawHook?.Dispose();
        _doDrawHook = null;
        _drawInterfaceHook?.Dispose();
        _drawInterfaceHook = null;
        _sandstormHook?.Dispose();
        _sandstormHook = null;
        _tileDrawSw = null;
        _wallDrawSw = null;
        _doDrawSw1 = null;
        _doDrawSw2 = null;
        _uiLayers?.Clear();
        _uiLayers = null;
        _sandstormColors = null;
        PatchedCount = 0;
    }

    private void TryHook(MethodInfo? target, ILContext.Manipulator manipulator, out ILHook? hook, string label)
    {
        hook = null;
        if (target is null)
            return;
        try
        {
            hook = new ILHook(target, manipulator);
        }
        catch (Exception ex)
        {
            Mod.Logger.Warn($"[Adamantine] Could not patch {label}: {ex.Message}");
        }
    }

    public static Stopwatch RestartTileDrawStopwatch()
    {
        Stopwatch sw = _tileDrawSw ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    public static Stopwatch RestartWallDrawStopwatch()
    {
        Stopwatch sw = _wallDrawSw ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    public static Stopwatch RestartDoDrawStopwatch1()
    {
        Stopwatch sw = _doDrawSw1 ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    public static Stopwatch RestartDoDrawStopwatch2()
    {
        Stopwatch sw = _doDrawSw2 ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    public static List<GameInterfaceLayer> GetReusedInterfaceLayers(IEnumerable<GameInterfaceLayer> source)
    {
        List<GameInterfaceLayer> dst = _uiLayers ??= new List<GameInterfaceLayer>(64);
        dst.Clear();
        dst.AddRange(source);
        return dst;
    }

    public static WeightedRandom<Color> GetClearedSandstormColors()
    {
        WeightedRandom<Color>? wr = _sandstormColors;
        if (wr is null)
        {
            wr = new WeightedRandom<Color>(Terraria.Main.rand);
            _sandstormColors = wr;
            return wr;
        }
        wr.elements.Clear();
        wr.needsRefresh = true;
        return wr;
    }

    internal static bool PatchTileDrawStopwatch(ILContext il) =>
        PatchStopwatchInPlace(il, RestartTileSwMethod);

    internal static bool PatchWallDrawStopwatch(ILContext il) =>
        PatchStopwatchInPlace(il, RestartWallSwMethod);

    internal static int PatchDoDrawStopwatches(ILContext il)
    {
        int count = 0;
        var c = new ILCursor(il);
        if (PatchStopwatchAtCursor(c, RestartDoDrawSw1Method))
            count++;
        if (PatchStopwatchAtCursor(c, RestartDoDrawSw2Method))
            count++;
        return count;
    }

    internal static bool PatchDrawInterfaceList(ILContext il)
    {
        if (ReuseUiLayersMethod is null)
            return false;

        var c = new ILCursor(il);
        if (!c.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Newobj &&
                     i.Operand is MethodReference mr &&
                     mr.DeclaringType.FullName == "System.Collections.Generic.List`1<Terraria.UI.GameInterfaceLayer>"))
        {
            return false;
        }

        c.Next!.OpCode = OpCodes.Call;
        c.Next!.Operand = ReuseUiLayersMethod;
        return true;
    }

    private static bool PatchStopwatchInPlace(ILContext il, MethodInfo? replacement) =>
        PatchStopwatchAtCursor(new ILCursor(il), replacement);

    private static bool PatchStopwatchAtCursor(ILCursor c, MethodInfo? replacement)
    {
        if (replacement is null)
            return false;

        int swLoc = -1;
        if (!c.TryGotoNext(MoveType.Before,
                i => i.MatchNewobj<Stopwatch>(),
                i => i.MatchStloc(out swLoc),
                i => i.MatchLdloc(out int ld) && ld == swLoc,
                i => i.MatchCallvirt<Stopwatch>(nameof(Stopwatch.Start))))
        {
            return false;
        }

        Instruction newobjInstr = c.Next!;
        Instruction stlocInstr = newobjInstr.Next!;
        Instruction ldlocInstr = stlocInstr.Next!;
        Instruction startInstr = ldlocInstr.Next!;

        newobjInstr.OpCode = OpCodes.Call;
        newobjInstr.Operand = replacement;
        ldlocInstr.OpCode = OpCodes.Nop;
        ldlocInstr.Operand = null;
        startInstr.OpCode = OpCodes.Nop;
        startInstr.Operand = null;
        return true;
    }

    internal static bool PatchSandstormEmitDust(ILContext il)
    {
        if (ResetSandstormColorsMethod is null)
            return false;

        var c = new ILCursor(il);
        if (!c.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Newobj &&
                     i.Operand is MethodReference mr &&
                     mr.DeclaringType.FullName.Contains("WeightedRandom", StringComparison.Ordinal)))
        {
            return false;
        }

        c.Next!.OpCode = OpCodes.Call;
        c.Next!.Operand = ResetSandstormColorsMethod;
        return true;
    }
}

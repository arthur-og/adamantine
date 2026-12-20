#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Events;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.Utilities;

namespace Adamantine.Core;

/// <summary>
/// Eliminates remaining per-frame / per-tick heap allocations and trampolines across vanilla Terraria
/// rendering and weather loops using strict in-place IL mutations:
/// - TileDrawing.Draw: eliminates 2x new Stopwatch() per frame (solid + non-solid passes).
/// - WallDrawing.DrawWalls: eliminates 1x new Stopwatch() per frame, skips pitch-black walls
///   above the Underworld BEFORE FullTile/WallLoader.PreDraw (when zero GlobalWall.PreDraw hooks
///   are registered), and replaces Lighting.GetCornerColors with GetCornerColorsDirect.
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

    // Hoisted per-frame state for WallDrawing.DrawWalls pitch-black skip & FullTileFast
    private static Func<WallDrawing, bool>? _getWallShowInvis;
    private static bool _zeroGlobalWallPreDrawHooks;
    private static bool _wallGridValid;
    private static int _wallAx;
    private static int _wallAy;
    private static int _wallAw;
    private static int _wallAh;
    private static Vector3[]? _wallColors;
    private static int _wallMapH;
    private static float _wallGb;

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
    private static readonly MethodInfo? ShouldSkipWallMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(ShouldSkipPitchBlackWall), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? FullTileFastMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(FullTileFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetCornerColorsDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetCornerColorsDirect), BindingFlags.Static | BindingFlags.Public);

    internal static int PatchedCount { get; private set; }
    internal static bool WallFastCullActive { get; private set; }
    internal static bool WallFullTileFastActive { get; private set; }
    internal static long WallCulled { get; private set; }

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
        _zeroGlobalWallPreDrawHooks = false;
        _wallGridValid = false;
        _wallColors = null;
        WallFastCullActive = false;
        WallFullTileFastActive = false;
        WallCulled = 0;
        PatchedCount = 0;

        try
        {
            FieldInfo? invisField = typeof(WallDrawing).GetField("_shouldShowInvisibleWalls", BindingFlags.Instance | BindingFlags.NonPublic);
            _getWallShowInvis = invisField is not null ? LightMapAccess.CompileFieldGetter<WallDrawing, bool>(invisField) : null;
        }
        catch
        {
            _getWallShowInvis = null;
        }

        TryHook(
            typeof(TileDrawing).GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public),
            il => { if (PatchTileDrawStopwatch(il)) PatchedCount++; },
            out _tileDrawHook,
            "TileDrawing.Draw");

        TryHook(
            typeof(WallDrawing).GetMethod("DrawWalls", BindingFlags.Instance | BindingFlags.Public),
            il =>
            {
                if (PatchWallDrawStopwatch(il)) PatchedCount++;
                if (PatchWallDrawingFastPaths(il)) WallFastCullActive = true;
            },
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

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        try
        {
            FieldInfo? preField = typeof(WallLoader).GetField("HookPreDraw", BindingFlags.Static | BindingFlags.NonPublic);
            _zeroGlobalWallPreDrawHooks = preField?.GetValue(null) is Array hooks && hooks.Length == 0;
        }
        catch
        {
            _zeroGlobalWallPreDrawHooks = false;
        }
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
        _wallGridValid = false;
        _wallColors = null;
        _getWallShowInvis = null;
        _zeroGlobalWallPreDrawHooks = false;
        WallFastCullActive = false;
        WallFullTileFastActive = false;
        WallCulled = 0;
        PatchedCount = 0;
    }

    internal static void ResetStats()
    {
        WallCulled = 0;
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
        Vector3[] colors = null!;
        bool valid = AdamantineConfig.FastRenderWallsEnabled &&
                     _zeroGlobalWallPreDrawHooks &&
                     LightMapAccess.TryGetActiveGridFast(
                         out _wallAx, out _wallAy, out _wallAw, out _wallAh, out _, out _,
                         out colors, out _wallMapH);
        _wallGridValid = valid;
        if (valid)
        {
            _wallColors = colors;
            _wallGb = Lighting.GlobalBrightness;
        }
        else
        {
            _wallColors = null;
        }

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
            wr = new WeightedRandom<Color>(Main.rand);
            _sandstormColors = wr;
            return wr;
        }
        wr.elements.Clear();
        wr.needsRefresh = true;
        return wr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipPitchBlackWall(int x, int y, ushort wall, Tile tile, int underworldLayer)
    {
        if (!_wallGridValid || y >= underworldLayer || wall >= WallID.Count || wall == 318 || tile.IsWallFullbright)
            return false;

        Vector3[]? colors = _wallColors;
        if (colors is null)
            return false;

        int lx = x - _wallAx;
        int ly = y - _wallAy;
        if ((uint)lx >= (uint)_wallAw || (uint)ly >= (uint)_wallAh)
            return false;

        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        if (!LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, _wallMapH, _wallGb))
            return false;

        WallCulled++;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool FullTileFast(WallDrawing self, int x, int y)
    {
        if ((uint)(x - 1) >= (uint)(Main.maxTilesX - 2) || (uint)y >= (uint)Main.maxTilesY)
            return false;

        Tile center = Main.tile[x, y];
        if (!center.HasTile)
            return false;

        ushort type = center.TileType;
        if (type < TileID.Sets.DrawsWalls.Length && TileID.Sets.DrawsWalls[type])
            return false;

        if (center.IsTileInvisible && !(_getWallShowInvis is not null ? _getWallShowInvis(self) : Main.ShouldShowInvisibleWalls()))
            return false;

        if (!Main.tileSolid[type] || Main.tileSolidTop[type])
            return false;

        if (!MatchesFullTileFrame(Main.tileLargeFrames[type] > 0, center.TileFrameX, center.TileFrameY))
            return false;

        return Main.tile[x - 1, y].BlockType == BlockType.Solid &&
               Main.tile[x + 1, y].BlockType == BlockType.Solid;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchesFullTileFrame(bool largeFrames, short frameX, short frameY)
    {
        if (largeFrames)
        {
            if (frameY != 18 && frameY != 108)
                return false;
            return (frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144);
        }

        if (frameY == 18)
            return (frameX >= 18 && frameX <= 54) || (frameX >= 108 && frameX <= 144);

        if (frameY >= 90 && frameY <= 196)
            return frameX <= 70 || (frameX >= 144 && frameX <= 232);

        return false;
    }

    internal static bool PatchTileDrawStopwatch(ILContext il) =>
        PatchStopwatchInPlace(il, RestartTileSwMethod);

    internal static bool PatchWallDrawStopwatch(ILContext il) =>
        PatchStopwatchInPlace(il, RestartWallSwMethod);

    internal static bool PatchWallDrawingFastPaths(ILContext il)
    {
        bool patchedDirectCorner = false;
        bool patchedBlackSkip = false;

        // Patch A: replace Lighting.GetCornerColors with GetCornerColorsDirect (in-place, zero trampoline).
        if (GetCornerColorsDirectMethod is not null)
        {
            var cCorner = new ILCursor(il);
            while (cCorner.TryGotoNext(MoveType.Before,
                       i => i.OpCode == OpCodes.Call &&
                            i.Operand is MethodReference mr &&
                            mr.Name == "GetCornerColors" &&
                            mr.DeclaringType.FullName == "Terraria.Lighting"))
            {
                cCorner.Next!.Operand = GetCornerColorsDirectMethod;
                patchedDirectCorner = true;
                cCorner.Index++;
            }
        }

        // Patch B: skip pitch-black walls above the Underworld BEFORE FullTile and WallLoader.PreDraw.
        if (ShouldSkipWallMethod is not null)
        {
            var c = new ILCursor(il);
            int uwLoc = -1;
            int xLoc = -1;
            int yLoc = -1;
            int tileLoc = -1;
            int wallLoc = -1;
            ILLabel? continueLabel = null;

            bool hasUw = c.TryGotoNext(MoveType.After,
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "get_UnderworldLayer" &&
                     mr.DeclaringType.FullName == "Terraria.Main",
                i => i.MatchStloc(out uwLoc));

            bool hasTile = hasUw && c.TryGotoNext(MoveType.After,
                i => i.MatchLdloc(out xLoc),
                i => i.MatchLdloc(out yLoc),
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "get_Item" &&
                     mr.DeclaringType.FullName == "Terraria.Tilemap",
                i => i.MatchStloc(out tileLoc));

            bool hasWallCheck = hasTile && c.TryGotoNext(MoveType.After,
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "get_wall" &&
                     mr.DeclaringType.FullName == "Terraria.Tile",
                i => i.OpCode == OpCodes.Ldind_U2,
                i => i.MatchStloc(out wallLoc),
                i => i.MatchLdloc(out int wl2) && wl2 == wallLoc,
                i => i.MatchLdcI4(0),
                i => i.MatchBle(out continueLabel));

            if (hasWallCheck && continueLabel is not null)
            {
                c.Emit(OpCodes.Ldloc, il.Body.Variables[xLoc]);
                c.Emit(OpCodes.Ldloc, il.Body.Variables[yLoc]);
                c.Emit(OpCodes.Ldloc, il.Body.Variables[wallLoc]);
                c.Emit(OpCodes.Ldloc, il.Body.Variables[tileLoc]);
                c.Emit(OpCodes.Ldloc, il.Body.Variables[uwLoc]);
                c.Emit(OpCodes.Call, ShouldSkipWallMethod);
                c.Emit(OpCodes.Brtrue, continueLabel);
                patchedBlackSkip = true;
            }
        }

        // Patch C: replace WallDrawing.FullTile(x, y) with center-first FullTileFast(self, x, y).
        bool patchedFullTile = false;
        if (FullTileFastMethod is not null)
        {
            var cFull = new ILCursor(il);
            while (cFull.TryGotoNext(MoveType.Before,
                       i => i.OpCode == OpCodes.Call &&
                            i.Operand is MethodReference mr &&
                            mr.Name == "FullTile" &&
                            mr.DeclaringType.FullName == "Terraria.GameContent.Drawing.WallDrawing"))
            {
                cFull.Next!.Operand = FullTileFastMethod;
                patchedFullTile = true;
                cFull.Index++;
            }
        }
        WallFullTileFastActive = patchedFullTile;

        return patchedDirectCorner || patchedBlackSkip || patchedFullTile;
    }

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
                     mr.Parameters.Count == 1 &&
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
                     mr.Parameters.Count == 0 &&
                     mr.DeclaringType.FullName.Contains("WeightedRandom", StringComparison.Ordinal)))
        {
            return false;
        }

        c.Next!.OpCode = OpCodes.Call;
        c.Next!.Operand = ResetSandstormColorsMethod;
        return true;
    }
}

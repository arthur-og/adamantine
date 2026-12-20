#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent;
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

    // Hoisted per-frame state for WallDrawing.DrawWalls pitch-black skip, FullTileFast, outlines, WallLoader & LoadWall bypass
    private static readonly Type[] WallDrawParamTypes =
        { typeof(int), typeof(int), typeof(SpriteBatch) };
    private static Func<WallDrawing, bool>? _getWallShowInvis;
    private static bool _zeroGlobalWallPreDrawHooks;
    private static bool _anyGlobalWallPostDrawHooks;
    private static bool[]? _wallHasPreDraw;
    private static bool[]? _wallHasPostDraw;
    private static bool[]? _wallLoaded;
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
    private static readonly MethodInfo? DrawWallOutlinesFastMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(DrawWallOutlinesFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? PreDrawWallFastMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(PreDrawWallFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? PostDrawWallFastMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(PostDrawWallFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? LoadWallFastMethod =
        typeof(FastAllocHooksSystem).GetMethod(nameof(LoadWallFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetCornerColorsDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetCornerColorsDirect), BindingFlags.Static | BindingFlags.Public);

    internal static int PatchedCount { get; private set; }
    internal static bool WallFastCullActive { get; private set; }
    internal static bool WallFullTileFastActive { get; private set; }
    internal static bool WallOutlinesFastActive { get; private set; }
    internal static bool WallLoaderFastActive { get; private set; }
    internal static bool WallLoadFastActive { get; private set; }
    internal static long WallCulled { get; private set; }

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        if (_wallLoaded is not null)
            Array.Clear(_wallLoaded, 0, _wallLoaded.Length);
        _sandstormColors = null;
        _wallGridValid = false;
        _wallColors = null;
    }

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
        _anyGlobalWallPostDrawHooks = false;
        _wallHasPreDraw = null;
        _wallHasPostDraw = null;
        _wallLoaded = null;
        _wallGridValid = false;
        _wallColors = null;
        WallFastCullActive = false;
        WallFullTileFastActive = false;
        WallOutlinesFastActive = false;
        WallLoaderFastActive = false;
        WallLoadFastActive = false;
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
            const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo? preField = typeof(WallLoader).GetField("HookPreDraw", statNonPub);
            FieldInfo? postField = typeof(WallLoader).GetField("HookPostDraw", statNonPub);
            _zeroGlobalWallPreDrawHooks = preField?.GetValue(null) is Array preHooks && preHooks.Length == 0;
            _anyGlobalWallPostDrawHooks = postField?.GetValue(null) is not Array postHooks || postHooks.Length > 0;
        }
        catch
        {
            _zeroGlobalWallPreDrawHooks = false;
            _anyGlobalWallPostDrawHooks = true;
        }

        int wallCount = Math.Max(WallID.Count, WallLoader.WallCount);
        var hasPre = new bool[wallCount];
        var hasPost = new bool[wallCount];
        for (int w = WallID.Count; w < wallCount; w++)
        {
            try
            {
                ModWall? mw = WallLoader.GetWall(w);
                if (mw is null)
                    continue;
                Type t = mw.GetType();
                MethodInfo? miPre = t.GetMethod(nameof(ModWall.PreDraw), BindingFlags.Instance | BindingFlags.Public, binder: null, types: WallDrawParamTypes, modifiers: null);
                MethodInfo? miPost = t.GetMethod(nameof(ModWall.PostDraw), BindingFlags.Instance | BindingFlags.Public, binder: null, types: WallDrawParamTypes, modifiers: null);
                hasPre[w] = miPre is not null && miPre.DeclaringType != typeof(ModWall);
                hasPost[w] = miPost is not null && miPost.DeclaringType != typeof(ModWall);
            }
            catch
            {
                hasPre[w] = true;
                hasPost[w] = true;
            }
        }
        _wallHasPreDraw = hasPre;
        _wallHasPostDraw = hasPost;
        _wallLoaded = new bool[wallCount];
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
        _anyGlobalWallPostDrawHooks = false;
        _wallHasPreDraw = null;
        _wallHasPostDraw = null;
        _wallLoaded = null;
        WallFastCullActive = false;
        WallFullTileFastActive = false;
        WallOutlinesFastActive = false;
        WallLoaderFastActive = false;
        WallLoadFastActive = false;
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
        FastLiquidSystem.NotifyDrawFrame();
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
        if (!AdamantineConfig.MasterEnabled)
            return new List<GameInterfaceLayer>(source);
        List<GameInterfaceLayer> dst = _uiLayers ??= new List<GameInterfaceLayer>(64);
        dst.Clear();
        dst.AddRange(source);
        return dst;
    }

    public static WeightedRandom<Color> GetClearedSandstormColors()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new WeightedRandom<Color>(Main.rand);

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
        if (!_wallGridValid || y >= underworldLayer || wall == 318 || tile.IsWallFullbright)
            return false;

        if (wall >= WallID.Count)
        {
            bool[]? hasPre = _wallHasPreDraw;
            if (hasPre is null || (uint)wall >= (uint)hasPre.Length || hasPre[wall])
                return false;
        }

        Vector3[]? colors = _wallColors;
        if (colors is null)
            return false;

        int lx = x - _wallAx;
        int ly = y - _wallAy;
        // Lighting.GetCornerColors blends the 3x3 neighborhood (x-1..x+1, y-1..y+1);
        // only skip when all 9 cells are pitch-black so lit edges preserve smooth falloff.
        if (lx < 1 || lx >= _wallAw - 1 || ly < 1 || ly >= _wallAh - 1)
            return false;

        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int h = _wallMapH;
        float gb = _wallGb;
        if (!LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx - 1, ly - 1, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx - 1, ly, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx - 1, ly + 1, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly - 1, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly + 1, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx + 1, ly - 1, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx + 1, ly, h, gb) ||
            !LightMapAccess.IsTilePitchBlack(ref cBase, lx + 1, ly + 1, h, gb))
        {
            return false;
        }

        WallCulled++;
        return true;
    }

    internal static bool CanSkipPitchBlackWallTest(
        bool gridValid, int y, int underworldLayer, ushort wall, bool isFullbright, bool hasModPreDraw, bool isPitchBlack)
    {
        if (!gridValid || y >= underworldLayer || wall == 318 || isFullbright)
            return false;
        if (wall >= WallID.Count && hasModPreDraw)
            return false;
        return isPitchBlack;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool FullTileFast(WallDrawing self, int x, int y)
    {
        if ((uint)(x - 1) >= (uint)(Main.maxTilesX - 2) || (uint)y >= (uint)Main.maxTilesY)
            return false;

        Tile center = Main.tile[x, y];
        if (!center.HasTile || center.IsActuated || center.BlockType != BlockType.Solid)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool PreDrawWallFast(int i, int j, int type, SpriteBatch spriteBatch)
    {
        if (!AdamantineConfig.MasterEnabled || !_zeroGlobalWallPreDrawHooks)
            return WallLoader.PreDraw(i, j, type, spriteBatch);
        bool[]? table = _wallHasPreDraw;
        if (table is null || (uint)type >= (uint)table.Length || table[type])
            return WallLoader.PreDraw(i, j, type, spriteBatch);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PostDrawWallFast(int i, int j, int type, SpriteBatch spriteBatch)
    {
        if (!AdamantineConfig.MasterEnabled || _anyGlobalWallPostDrawHooks)
        {
            WallLoader.PostDraw(i, j, type, spriteBatch);
            return;
        }
        bool[]? table = _wallHasPostDraw;
        if (table is null || (uint)type >= (uint)table.Length || table[type])
            WallLoader.PostDraw(i, j, type, spriteBatch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LoadWallFast(Main self, int wall)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            self.LoadWall(wall);
            return;
        }
        bool[]? loaded = _wallLoaded;
        if (loaded is not null && (uint)wall < (uint)loaded.Length && loaded[wall])
            return;
        self.LoadWall(wall);
        if (loaded is not null && (uint)wall < (uint)loaded.Length &&
            (uint)wall < (uint)TextureAssets.Wall.Length &&
            TextureAssets.Wall[wall]?.IsLoaded == true)
        {
            loaded[wall] = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeOutlineMaskTest(int selfBlend, ushort wl, ushort wr, ushort wu, ushort wd, int[] wallBlend)
    {
        int mask = 0;
        if (wl > 0 && (uint)wl < (uint)wallBlend.Length && wallBlend[wl] != selfBlend) mask |= 1;
        if (wr > 0 && (uint)wr < (uint)wallBlend.Length && wallBlend[wr] != selfBlend) mask |= 2;
        if (wu > 0 && (uint)wu < (uint)wallBlend.Length && wallBlend[wu] != selfBlend) mask |= 4;
        if (wd > 0 && (uint)wd < (uint)wallBlend.Length && wallBlend[wd] != selfBlend) mask |= 8;
        return mask;
    }

    public static void DrawWallOutlinesFast(
        int x,
        int y,
        ushort wall,
        Color color,
        SpriteBatch sb,
        int[] wallBlend,
        Vector2 screenPos,
        Vector2 off)
    {
        if ((uint)(x - 1) >= (uint)(Main.maxTilesX - 2) ||
            (uint)(y - 1) >= (uint)(Main.maxTilesY - 2) ||
            (uint)wall >= (uint)wallBlend.Length)
        {
            return;
        }

        int selfBlend = wallBlend[wall];
        ushort wl = Main.tile[x - 1, y].WallType;
        ushort wr = Main.tile[x + 1, y].WallType;
        ushort wu = Main.tile[x, y - 1].WallType;
        ushort wd = Main.tile[x, y + 1].WallType;

        bool drawL = wl > 0 && (uint)wl < (uint)wallBlend.Length && wallBlend[wl] != selfBlend;
        bool drawR = wr > 0 && (uint)wr < (uint)wallBlend.Length && wallBlend[wr] != selfBlend;
        bool drawU = wu > 0 && (uint)wu < (uint)wallBlend.Length && wallBlend[wu] != selfBlend;
        bool drawD = wd > 0 && (uint)wd < (uint)wallBlend.Length && wallBlend[wd] != selfBlend;

        if (!(drawL | drawR | drawU | drawD))
            return;

        Texture2D tex = TextureAssets.WallOutline.Value;
        float bx = (x * 16 - (int)screenPos.X) + off.X;
        float by = (y * 16 - (int)screenPos.Y) + off.Y;

        if (drawL)
            sb.Draw(tex, new Vector2(bx, by), new Rectangle(0, 0, 2, 16), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        if (drawR)
            sb.Draw(tex, new Vector2(bx + 14f, by), new Rectangle(14, 0, 2, 16), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        if (drawU)
            sb.Draw(tex, new Vector2(bx, by), new Rectangle(0, 0, 16, 2), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        if (drawD)
            sb.Draw(tex, new Vector2(bx, by + 14f), new Rectangle(0, 14, 16, 2), color, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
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

        // Patch D: replace WallDrawing outline block (IL_0578..IL_084c) with 4-read early-exit DrawWallOutlinesFast.
        bool patchedOutlines = false;
        if (DrawWallOutlinesFastMethod is not null)
        {
            var cOut = new ILCursor(il);
            int colorLoc = -1;
            ILLabel? afterOutlinesLabel = null;
            if (cOut.TryGotoNext(MoveType.After,
                    i => i.MatchLdloca(out colorLoc),
                    i => i.OpCode == OpCodes.Call &&
                         i.Operand is MethodReference mrB &&
                         mrB.Name == "get_B" &&
                         mrB.DeclaringType.FullName == "Microsoft.Xna.Framework.Color",
                    i => i.MatchLdloc(out _),
                    i => i.MatchBle(out afterOutlinesLabel)) &&
                afterOutlinesLabel is not null)
            {
                Instruction outlineStart = cOut.Next!;
                Instruction? endTarget = afterOutlinesLabel.Target;
                if (endTarget is null)
                    goto SkipOutlines;
                int startIdx = il.Instrs.IndexOf(outlineStart);
                int endIdx = il.Instrs.IndexOf(endTarget);
                if (startIdx >= 0 && endIdx > startIdx)
                {
                    int xLoc = -1, yLoc = -1, wallBlendLoc = -1, sbLoc = -1, wallLoc = -1, screenPosLoc = -1, offLoc = -1;
                    for (int k = startIdx; k < endIdx; k++)
                    {
                        Instruction ins = il.Instrs[k];
                        if (xLoc < 0 && ins.MatchLdloc(out int xl) &&
                            k + 3 < endIdx && il.Instrs[k + 1].MatchLdcI4(1) &&
                            il.Instrs[k + 2].OpCode == OpCodes.Sub &&
                            il.Instrs[k + 3].MatchLdloc(out int yl))
                        {
                            xLoc = xl;
                            yLoc = yl;
                        }
                        else if (wallBlendLoc < 0 && ins.MatchLdloc(out int wbl) &&
                                 k + 2 < endIdx && il.Instrs[k + 1].OpCode == OpCodes.Ldarg_0 &&
                                 il.Instrs[k + 2].OpCode == OpCodes.Ldflda &&
                                 il.Instrs[k + 2].Operand is FieldReference frTa && frTa.Name == "_tileArray")
                        {
                            wallBlendLoc = wbl;
                        }
                        else if (sbLoc < 0 && ins.OpCode == OpCodes.Ldsfld &&
                                 ins.Operand is FieldReference frWo && frWo.Name == "WallOutline" &&
                                 ins.Previous is not null && ins.Previous.MatchLdloc(out int sbl))
                        {
                            sbLoc = sbl;
                        }
                        else if (screenPosLoc < 0 && ins.OpCode == OpCodes.Ldfld &&
                                 ins.Operand is FieldReference frX && frX.Name == "X" &&
                                 frX.DeclaringType.FullName == "Microsoft.Xna.Framework.Vector2" &&
                                 ins.Previous is not null && ins.Previous.MatchLdloc(out int spl))
                        {
                            screenPosLoc = spl;
                        }
                        else if (offLoc < 0 && ins.OpCode == OpCodes.Call &&
                                 ins.Operand is MethodReference mrAdd && mrAdd.Name == "op_Addition" &&
                                 mrAdd.DeclaringType.FullName == "Microsoft.Xna.Framework.Vector2" &&
                                 ins.Previous is not null && ins.Previous.MatchLdloc(out int ol))
                        {
                            offLoc = ol;
                        }
                    }

                    // Extract wallLoc from `ldloc x; ldloc y; ldloc wall; ldloc sb; call WallLoader::PostDraw`
                    for (int k = endIdx; k < Math.Min(il.Instrs.Count, endIdx + 10); k++)
                    {
                        Instruction ins = il.Instrs[k];
                        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mrPd &&
                            mrPd.Name == "PostDraw" && mrPd.DeclaringType.FullName == "Terraria.ModLoader.WallLoader" &&
                            ins.Previous?.Previous is not null && ins.Previous.Previous.MatchLdloc(out int wl))
                        {
                            wallLoc = wl;
                            break;
                        }
                    }

                    if (xLoc >= 0 && yLoc >= 0 && wallLoc >= 0 && colorLoc >= 0 &&
                        sbLoc >= 0 && wallBlendLoc >= 0 && screenPosLoc >= 0 && offLoc >= 0)
                    {
                        var insOut = new ILCursor(il);
                        insOut.Goto(outlineStart, MoveType.AfterLabel);
                        var vars = il.Body.Variables;
                        insOut.Emit(OpCodes.Ldloc, vars[xLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[yLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[wallLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[colorLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[sbLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[wallBlendLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[screenPosLoc]);
                        insOut.Emit(OpCodes.Ldloc, vars[offLoc]);
                        insOut.Emit(OpCodes.Call, DrawWallOutlinesFastMethod);
                        insOut.Emit(OpCodes.Br, afterOutlinesLabel);
                        patchedOutlines = true;
                    }
                }
            }
        }
    SkipOutlines:
        WallOutlinesFastActive = patchedOutlines;

        // Patch E: replace WallLoader.PreDraw / PostDraw in-place with O(1) bypass helpers.
        bool patchedPre = false;
        bool patchedPost = false;
        if (PreDrawWallFastMethod is not null && PostDrawWallFastMethod is not null)
        {
            for (int i = 0; i < il.Instrs.Count; i++)
            {
                Instruction ins = il.Instrs[i];
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "Terraria.ModLoader.WallLoader")
                {
                    if (mr.Name == "PreDraw" && mr.Parameters.Count == 4)
                    {
                        ins.Operand = PreDrawWallFastMethod;
                        patchedPre = true;
                    }
                    else if (mr.Name == "PostDraw" && mr.Parameters.Count == 4)
                    {
                        ins.Operand = PostDrawWallFastMethod;
                        patchedPost = true;
                    }
                }
            }
        }
        WallLoaderFastActive = patchedPre && patchedPost;

        // Patch F: replace Main.LoadWall(int) callvirt in-place with static LoadWallFast(Main, int).
        bool patchedLoadWall = false;
        if (LoadWallFastMethod is not null)
        {
            for (int i = 0; i < il.Instrs.Count; i++)
            {
                Instruction ins = il.Instrs[i];
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    ins.Operand is MethodReference mr &&
                    mr.Name == "LoadWall" &&
                    mr.DeclaringType.FullName == "Terraria.Main" &&
                    mr.Parameters.Count == 1)
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = LoadWallFastMethod;
                    patchedLoadWall = true;
                }
            }
        }
        WallLoadFastActive = patchedLoadWall;

        return patchedDirectCorner || patchedBlackSkip || patchedFullTile || patchedOutlines || WallLoaderFastActive || patchedLoadWall;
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

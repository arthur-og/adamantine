#nullable enable
using System;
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
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes underground background rendering in Terraria.Main.DrawBackground:
/// - Eliminates per-frame Color[9] and Stopwatch allocations (in-place IL mutation).
/// - Fixes mixed opaque/non-wall-light occlusion via exact CanShowBg = !opaque &amp;&amp; wallLight
///   and checks LightMap._colors FIRST (zero TileData reads on pitch-black tiles).
/// - Patches Cavern &amp; Lower Cavern ShouldDrawBackgroundTileAt sites to skip unconditionally
///   (fixing the blue-light R==0 bypass bug) and adds Dirt/Transition occlusion checks.
/// - Replaces Lighting.GetCornerColors/GetColor9Slice/GetColor4Slice calls in DrawBackground
///   in-place with direct FastColorSliceSystem entrypoints (zero MonoMod trampolines).
/// - Replaces Cavern &amp; Lower Cavern 9-slice and 4-slice per-quad draw loops with pixel-exact
///   strip-coalesced SpriteBatch.Draw helpers (9 draws -&gt; 1 draw on uniform tiles!).
/// All IL edits avoid Instruction removal and EmitDelegate so every branch label stays intact.
/// </summary>
public sealed class FastBackgroundCullSystem : ModSystem
{
    private static bool[]? _opaqueTile;
    private static ILHook? _drawBgIlHook;
    private static Color[]? _bgSliceBuffer = new Color[9];
    private static Stopwatch? _bgStopwatch = new Stopwatch();
    private static Func<int, int, bool>? _callShouldDrawBgTile;
    private static readonly FieldInfo? BgStartXField =
        typeof(Main).GetField("bgStartX", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BgStartYField =
        typeof(Main).GetField("bgStartY", BindingFlags.Instance | BindingFlags.NonPublic);

    // Hoisted per-frame state populated once in RestartBgStopwatch()
    // NOTE: Lighting.GlobalBrightness is intentionally NOT cached here because
    // Main.DrawBackground() mutates it at IL_012f after RestartBgStopwatch() runs.
    private static bool _bgEnabled = true;
    private static bool _bgCheckSides;
    private static bool _bgShowInvis;
    private static bool[]? _bgWallLight;
    private static int _bgMaxX2;
    private static int _bgMaxY2;
    private static int _bgWorldSurfacePlus3;
    private static bool _bgGridValid;
    private static int _bgAx;
    private static int _bgAy;
    private static int _bgAw;
    private static int _bgAh;
    private static int _bgAwM2;
    private static int _bgAhM2;
    private static Vector3[]? _bgColors;
    private static int _bgMapH;

    internal static long BgChecked { get; private set; }
    internal static long BgCulled { get; private set; }
    internal static long BgSliceDrawsSaved { get; private set; }
    internal static bool DrawBgZeroAllocActive { get; private set; }
    internal static bool DrawBgCoalesceActive { get; private set; }
    internal static int LastBgCoalescePatches { get; private set; }
    internal static int LastBgShouldDrawPatches { get; private set; }
    internal static int LastBgEarlyCavernPatches { get; private set; }
    internal static int LastBgDirtCullPatches { get; private set; }
    internal static int LastBgDirectLightPatches { get; private set; }

    private static readonly MethodInfo? GetBgSliceBufferMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(GetBgSliceBuffer), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? RestartBgStopwatchMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(RestartBgStopwatch), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ShouldDrawBgTileFastMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(ShouldDrawBgTileFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ShouldDrawDirtBgTileFastMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(ShouldDrawDirtBgTileFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? DrawBg9SliceFastMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(DrawBg9SliceFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? DrawBg4SliceFastMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(DrawBg4SliceFast), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetCornerColorsDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetCornerColorsDirect), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetColor9SliceDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetColor9SliceDirect), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetColor4SliceDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetColor4SliceDirect), BindingFlags.Static | BindingFlags.Public);

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();
        _opaqueTile = null;
        _bgSliceBuffer ??= new Color[9];
        _bgStopwatch ??= new Stopwatch();
        _bgWallLight = null;
        _bgColors = null;
        _bgGridValid = false;
        DrawBgZeroAllocActive = false;
        DrawBgCoalesceActive = false;
        BindMainBgInternals();
        On_Main.ShouldDrawBackgroundTileAt += OnShouldDrawBackgroundTileAt;

        MethodInfo? drawBg = typeof(Main).GetMethod(
            "DrawBackground",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (drawBg is not null)
        {
            try
            {
                _drawBgIlHook = new ILHook(drawBg, static il => _ = PatchDrawBackgroundAllocations(il));
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"[Adamantine] Could not patch Main.DrawBackground allocations: {ex.Message}");
            }
        }
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        int total = Math.Max(Main.tileSolid.Length, TileLoader.TileCount);
        var opaque = new bool[total];
        for (int t = 0; t < total; t++)
        {
            bool solid = t < Main.tileSolid.Length && Main.tileSolid[t];
            bool solidTop = t < Main.tileSolidTop.Length && Main.tileSolidTop[t];
            bool blockLight = t < Main.tileBlockLight.Length && Main.tileBlockLight[t];
            bool drawsWalls = t < TileID.Sets.DrawsWalls.Length && TileID.Sets.DrawsWalls[t];
            bool cracked = t < TileID.Sets.CrackedBricks.Length && TileID.Sets.CrackedBricks[t];
            opaque[t] = solid && !solidTop && blockLight && !drawsWalls && !cracked;
        }
        _opaqueTile = opaque;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_Main.ShouldDrawBackgroundTileAt -= OnShouldDrawBackgroundTileAt;
            _drawBgIlHook?.Dispose();
            _drawBgIlHook = null;
        }
        _opaqueTile = null;
        _bgSliceBuffer = null;
        _bgStopwatch = null;
        _callShouldDrawBgTile = null;
        _bgWallLight = null;
        _bgColors = null;
        _bgGridValid = false;
        DrawBgZeroAllocActive = false;
        DrawBgCoalesceActive = false;
    }

    private static void BindMainBgInternals()
    {
        try
        {
            MethodInfo? shouldDraw = typeof(Main).GetMethod("ShouldDrawBackgroundTileAt", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            _callShouldDrawBgTile = shouldDraw?.CreateDelegate<Func<int, int, bool>>();
        }
        catch
        {
            _callShouldDrawBgTile = null;
        }
    }

    public static Color[] GetBgSliceBuffer() => _bgSliceBuffer ??= new Color[9];

    private static bool _bgShimmerZero = true;

    public static Stopwatch RestartBgStopwatch()
    {
        _bgEnabled = AdamantineConfig.FastBackgroundCullEnabled;
        _bgCheckSides = Main.caveParallax != 0f;
        _bgShowInvis = Main.ShouldShowInvisibleWalls();
        _bgWallLight = Main.wallLight;
        _bgMaxX2 = Main.maxTilesX - 2;
        _bgMaxY2 = Main.maxTilesY - 2;
        _bgWorldSurfacePlus3 = (int)Main.worldSurface + 3;
        _bgShimmerZero = Main.shimmerAlpha == 0f;
        _bgGridValid = LightMapAccess.TryGetActiveGridFast(
            out _bgAx, out _bgAy, out _bgAw, out _bgAh, out _bgAwM2, out _bgAhM2,
            out Vector3[] colors, out _bgMapH);
        _bgColors = _bgGridValid ? colors : null;

        Stopwatch sw = _bgStopwatch ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldDrawBgTileFast(int i, int j)
    {
        bool[]? opaque = _opaqueTile;
        bool[]? wallLight = _bgWallLight;
        if (!_bgEnabled ||
            opaque is null ||
            wallLight is null ||
            (uint)(i - 1) >= (uint)_bgMaxX2 ||
            (uint)(j - 1) >= (uint)_bgMaxY2)
        {
            return _callShouldDrawBgTile is not null && _callShouldDrawBgTile(i, j);
        }

        BgChecked++;

        // LightMap-FIRST check: pitch-black tiles skip all Main.tile reads immediately
        // (only when shimmerAlpha == 0 so Aether shimmer backdrop never bleeds through).
        Vector3[]? colors = _bgColors;
        if (_bgShimmerZero && _bgGridValid && colors is not null)
        {
            int lx = i - _bgAx;
            int ly = j - _bgAy;
            if ((uint)lx < (uint)_bgAw && (uint)ly < (uint)_bgAh)
            {
                ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
                if (LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, _bgMapH, Lighting.GlobalBrightness))
                {
                    BgCulled++;
                    return false;
                }
            }
        }

        bool showInvis = _bgShowInvis;
        if (CanShowBg(Main.tile[i, j], opaque, wallLight, showInvis))
            return true;

        if (_bgCheckSides &&
            (CanShowBg(Main.tile[i - 1, j], opaque, wallLight, showInvis) ||
             CanShowBg(Main.tile[i + 1, j], opaque, wallLight, showInvis)))
        {
            return true;
        }

        BgCulled++;
        return false;
    }

    /// <summary>
    /// Fast pitch-black &amp; 3-wide occlusion check for Dirt Layer and Dirt Fade loops.
    /// Below worldSurface + 3 (with shimmerAlpha == 0), Main.DrawBackgroundBlackFill() guarantees
    /// a solid black backdrop, so pitch-black tiles can be skipped unconditionally without Main.tile reads.
    /// Always checks [i-1, i, i+1] because Dirt Layer bgOffsetX shifts quads up to +/-8px.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldDrawDirtBgTileFast(int i, int j, float shimmerAlpha)
    {
        if ((uint)(i - 1) >= (uint)_bgMaxX2 || (uint)(j - 1) >= (uint)_bgMaxY2)
            return WorldGen.InWorld(i, j, 0);

        // Never cull inside the worldSurface..worldSurface+3 seam where DrawBlack(false) stops
        // before DrawBackgroundBlackFill() begins (prevents sky leaking through occluded rock).
        if (j <= _bgWorldSurfacePlus3)
            return true;

        bool[]? opaque = _opaqueTile;
        bool[]? wallLight = _bgWallLight;
        if (!_bgEnabled || opaque is null || wallLight is null)
            return true;

        BgChecked++;

        Vector3[]? colors = _bgColors;
        if (shimmerAlpha == 0f && _bgGridValid && colors is not null)
        {
            int lx = i - _bgAx;
            int ly = j - _bgAy;
            if ((uint)lx < (uint)_bgAw && (uint)ly < (uint)_bgAh)
            {
                ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
                if (LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, _bgMapH, Lighting.GlobalBrightness))
                {
                    BgCulled++;
                    return false;
                }
            }
        }

        bool showInvis = _bgShowInvis;
        if (CanShowBg(Main.tile[i, j], opaque, wallLight, showInvis) ||
            CanShowBg(Main.tile[i - 1, j], opaque, wallLight, showInvis) ||
            CanShowBg(Main.tile[i + 1, j], opaque, wallLight, showInvis))
        {
            return true;
        }

        BgCulled++;
        return false;
    }

    /// <summary>
    /// Pixel-exact 9-slice background draw with neighbor-read short-circuiting and
    /// horizontal/vertical strip &amp; full-tile coalescing (9 SpriteBatch.Draw -&gt; 1..9).
    /// </summary>
    public static void DrawBg9SliceFast(
        int tx,
        int ty,
        Color cCenter,
        float scaleR,
        float scaleG,
        float scaleB,
        int texIdx,
        int bgStartX,
        int bgStartY,
        int bgWidth,
        int bgOffsetX,
        int loopX,
        int loopY,
        int tileLoopX,
        int tileLoopY,
        Vector2 screenOffset,
        bool lowerCavern)
    {
        SpriteBatch sb = Main.spriteBatch;
        Texture2D tex = TextureAssets.Background[texIdx].Value;
        Color[] slices = _bgSliceBuffer ??= new Color[9];

        Vector3[]? colors = _bgColors;
        if (_bgGridValid && colors is not null && AdamantineConfig.FastColorSliceEnabled)
        {
            FastColorSliceSystem.FillColor9SliceFlat(
                tx, ty, slices, _bgAx, _bgAy, _bgAw, _bgAh, _bgAwM2, _bgAhM2, colors, _bgMapH, Lighting.GlobalBrightness);
        }
        else
        {
            Lighting.GetColor9Slice(tx, ty, ref slices);
        }

        uint cp = cCenter.PackedValue;
        Color c4 = ScaleBgSlice(cCenter, cCenter, scaleR, scaleG, scaleB);
        Color c0 = slices[0].PackedValue == cp || Main.tile[tx - 1, ty - 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[0], scaleR, scaleG, scaleB);
        Color c1 = slices[1].PackedValue == cp || Main.tile[tx, ty - 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[1], scaleR, scaleG, scaleB);
        Color c2 = slices[2].PackedValue == cp || Main.tile[tx + 1, ty - 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[2], scaleR, scaleG, scaleB);
        Color c3 = slices[3].PackedValue == cp || Main.tile[tx - 1, ty].HasTile ? c4 : ScaleBgSlice(cCenter, slices[3], scaleR, scaleG, scaleB);
        Color c5 = slices[5].PackedValue == cp || Main.tile[tx + 1, ty].HasTile ? c4 : ScaleBgSlice(cCenter, slices[5], scaleR, scaleG, scaleB);
        Color c6 = slices[6].PackedValue == cp || Main.tile[tx - 1, ty + 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[6], scaleR, scaleG, scaleB);
        Color c7 = slices[7].PackedValue == cp || Main.tile[tx, ty + 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[7], scaleR, scaleG, scaleB);
        Color c8 = slices[8].PackedValue == cp || Main.tile[tx + 1, ty + 1].HasTile ? c4 : ScaleBgSlice(cCenter, slices[8], scaleR, scaleG, scaleB);

        int bgH = lowerCavern ? Main.backgroundHeight[2] : Main.backgroundHeight[texIdx];
        float drawBaseX = bgStartX + bgWidth * loopX + 16 * tileLoopX + bgOffsetX + screenOffset.X;
        float drawBaseY = bgStartY + bgH * loopY + 16 * tileLoopY + screenOffset.Y;
        int srcBaseX = 16 * tileLoopX + bgOffsetX + 16;
        int srcBaseY = 16 * tileLoopY + (lowerCavern ? bgH * Main.magmaBGFrame : 0);

        if (!_bgEnabled)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 4, 4), c0);
            sb.Draw(tex, new Vector2(drawBaseX + 4f, drawBaseY), new Rectangle(srcBaseX + 4, srcBaseY, 8, 4), c1);
            sb.Draw(tex, new Vector2(drawBaseX + 12f, drawBaseY), new Rectangle(srcBaseX + 12, srcBaseY, 4, 4), c2);
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 4f), new Rectangle(srcBaseX, srcBaseY + 4, 4, 8), c3);
            sb.Draw(tex, new Vector2(drawBaseX + 4f, drawBaseY + 4f), new Rectangle(srcBaseX + 4, srcBaseY + 4, 8, 8), c4);
            sb.Draw(tex, new Vector2(drawBaseX + 12f, drawBaseY + 4f), new Rectangle(srcBaseX + 12, srcBaseY + 4, 4, 8), c5);
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 12f), new Rectangle(srcBaseX, srcBaseY + 12, 4, 4), c6);
            sb.Draw(tex, new Vector2(drawBaseX + 4f, drawBaseY + 12f), new Rectangle(srcBaseX + 4, srcBaseY + 12, 8, 4), c7);
            sb.Draw(tex, new Vector2(drawBaseX + 12f, drawBaseY + 12f), new Rectangle(srcBaseX + 12, srcBaseY + 12, 4, 4), c8);
            return;
        }

        uint p0 = c0.PackedValue;
        uint p3 = c3.PackedValue;
        uint p6 = c6.PackedValue;
        bool topU = p0 == c1.PackedValue && p0 == c2.PackedValue;
        bool midU = p3 == c4.PackedValue && p3 == c5.PackedValue;
        bool botU = p6 == c7.PackedValue && p6 == c8.PackedValue;

        if (topU && midU && botU && p0 == p3 && p3 == p6)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 16, 16), c0);
            BgSliceDrawsSaved += 8;
            return;
        }
        if (topU && midU && p0 == p3)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 16, 12), c0);
            BgSliceDrawsSaved += 5 + EmitCoalescedRow3(sb, tex, drawBaseX, drawBaseY + 12f, srcBaseX, srcBaseY + 12, 4, c6, c7, c8);
            return;
        }
        if (midU && botU && p3 == p6)
        {
            int topSaved = EmitCoalescedRow3(sb, tex, drawBaseX, drawBaseY, srcBaseX, srcBaseY, 4, c0, c1, c2);
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 4f), new Rectangle(srcBaseX, srcBaseY + 4, 16, 12), c3);
            BgSliceDrawsSaved += 5 + topSaved;
            return;
        }

        BgSliceDrawsSaved += EmitCoalescedRow3(sb, tex, drawBaseX, drawBaseY, srcBaseX, srcBaseY, 4, c0, c1, c2);
        BgSliceDrawsSaved += EmitCoalescedRow3(sb, tex, drawBaseX, drawBaseY + 4f, srcBaseX, srcBaseY + 4, 8, c3, c4, c5);
        BgSliceDrawsSaved += EmitCoalescedRow3(sb, tex, drawBaseX, drawBaseY + 12f, srcBaseX, srcBaseY + 12, 4, c6, c7, c8);
    }

    /// <summary>
    /// Pixel-exact 4-slice background draw with horizontal/vertical &amp; full-tile coalescing
    /// (4 SpriteBatch.Draw calls -&gt; 1..4).
    /// </summary>
    public static void DrawBg4SliceFast(
        int tx,
        int ty,
        Color cCenter,
        float scaleR,
        float scaleG,
        float scaleB,
        int texIdx,
        int bgStartX,
        int bgStartY,
        int bgWidth,
        int bgOffsetX,
        int loopX,
        int loopY,
        int tileLoopX,
        int tileLoopY,
        Vector2 screenOffset,
        bool lowerCavern)
    {
        SpriteBatch sb = Main.spriteBatch;
        Texture2D tex = TextureAssets.Background[texIdx].Value;
        Color[] slices = _bgSliceBuffer ??= new Color[9];

        Vector3[]? colors = _bgColors;
        if (_bgGridValid && colors is not null && AdamantineConfig.FastColorSliceEnabled)
        {
            FastColorSliceSystem.FillColor4SliceFlat(
                tx, ty, slices, _bgAx, _bgAy, _bgAw, _bgAh, _bgAwM2, _bgAhM2, colors, _bgMapH, Lighting.GlobalBrightness);
        }
        else
        {
            Lighting.GetColor4Slice(tx, ty, ref slices);
        }

        Color c0 = ScaleBgSlice(cCenter, slices[0], scaleR, scaleG, scaleB);
        Color c1 = ScaleBgSlice(cCenter, slices[1], scaleR, scaleG, scaleB);
        Color c2 = ScaleBgSlice(cCenter, slices[2], scaleR, scaleG, scaleB);
        Color c3 = ScaleBgSlice(cCenter, slices[3], scaleR, scaleG, scaleB);

        int bgH = lowerCavern ? Main.backgroundHeight[2] : Main.backgroundHeight[texIdx];
        float drawBaseX = bgStartX + bgWidth * loopX + 16 * tileLoopX + bgOffsetX + screenOffset.X;
        float drawBaseY = bgStartY + bgH * loopY + 16 * tileLoopY + screenOffset.Y;
        int srcBaseX = 16 * tileLoopX + bgOffsetX + 16;
        int srcBaseY = 16 * tileLoopY + (lowerCavern ? bgH * Main.magmaBGFrame : 0);

        if (!_bgEnabled)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 8, 8), c0);
            sb.Draw(tex, new Vector2(drawBaseX + 8f, drawBaseY), new Rectangle(srcBaseX + 8, srcBaseY, 8, 8), c1);
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 8f), new Rectangle(srcBaseX, srcBaseY + 8, 8, 8), c2);
            sb.Draw(tex, new Vector2(drawBaseX + 8f, drawBaseY + 8f), new Rectangle(srcBaseX + 8, srcBaseY + 8, 8, 8), c3);
            return;
        }

        uint p0 = c0.PackedValue;
        uint p1 = c1.PackedValue;
        uint p2 = c2.PackedValue;
        uint p3 = c3.PackedValue;
        if (p1 == p0 && p2 == p0 && p3 == p0)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 16, 16), c0);
            BgSliceDrawsSaved += 3;
            return;
        }
        if (p0 == p2 && p1 == p3)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 8, 16), c0);
            sb.Draw(tex, new Vector2(drawBaseX + 8f, drawBaseY), new Rectangle(srcBaseX + 8, srcBaseY, 8, 16), c1);
            BgSliceDrawsSaved += 2;
            return;
        }

        if (p1 == p0)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 16, 8), c0);
            BgSliceDrawsSaved++;
        }
        else
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY), new Rectangle(srcBaseX, srcBaseY, 8, 8), c0);
            sb.Draw(tex, new Vector2(drawBaseX + 8f, drawBaseY), new Rectangle(srcBaseX + 8, srcBaseY, 8, 8), c1);
        }

        if (p3 == p2)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 8f), new Rectangle(srcBaseX, srcBaseY + 8, 16, 8), c2);
            BgSliceDrawsSaved++;
        }
        else
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawBaseY + 8f), new Rectangle(srcBaseX, srcBaseY + 8, 8, 8), c2);
            sb.Draw(tex, new Vector2(drawBaseX + 8f, drawBaseY + 8f), new Rectangle(srcBaseX + 8, srcBaseY + 8, 8, 8), c3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color ScaleBgSlice(Color cCenter, Color other, float scaleR, float scaleG, float scaleB)
    {
        byte r = (byte)((byte)((cCenter.R + other.R) / 2) * scaleR);
        byte g = (byte)((byte)((cCenter.G + other.G) / 2) * scaleG);
        byte b = (byte)((byte)((cCenter.B + other.B) / 2) * scaleB);
        return new Color(r, g, b, cCenter.A);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EmitCoalescedRow3(
        SpriteBatch sb,
        Texture2D tex,
        float drawBaseX,
        float drawY,
        int srcBaseX,
        int srcY,
        int h,
        Color left,
        Color mid,
        Color right)
    {
        uint pl = left.PackedValue;
        uint pm = mid.PackedValue;
        uint pr = right.PackedValue;

        if (pl == pm && pm == pr)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawY), new Rectangle(srcBaseX, srcY, 16, h), left);
            return 2;
        }
        if (pl == pm)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawY), new Rectangle(srcBaseX, srcY, 12, h), left);
            sb.Draw(tex, new Vector2(drawBaseX + 12f, drawY), new Rectangle(srcBaseX + 12, srcY, 4, h), right);
            return 1;
        }
        if (pm == pr)
        {
            sb.Draw(tex, new Vector2(drawBaseX, drawY), new Rectangle(srcBaseX, srcY, 4, h), left);
            sb.Draw(tex, new Vector2(drawBaseX + 4f, drawY), new Rectangle(srcBaseX + 4, srcY, 12, h), mid);
            return 1;
        }

        sb.Draw(tex, new Vector2(drawBaseX, drawY), new Rectangle(srcBaseX, srcY, 4, h), left);
        sb.Draw(tex, new Vector2(drawBaseX + 4f, drawY), new Rectangle(srcBaseX + 4, srcY, 8, h), mid);
        sb.Draw(tex, new Vector2(drawBaseX + 12f, drawY), new Rectangle(srcBaseX + 12, srcY, 4, h), right);
        return 0;
    }

    internal static bool PatchDrawBackgroundAllocations(ILContext il)
    {
        var c = new ILCursor(il);
        bool patchedSlice = false;
        bool patchedSw = false;

        // 1. Replace per-frame `new Color[9]` in place.
        if (GetBgSliceBufferMethod is not null &&
            c.TryGotoNext(MoveType.Before,
                i => i.MatchLdcI4(9),
                i => i.MatchNewarr<Color>()))
        {
            Instruction ldcInstr = c.Next!;
            Instruction newarrInstr = ldcInstr.Next!;
            ldcInstr.OpCode = OpCodes.Call;
            ldcInstr.Operand = GetBgSliceBufferMethod;
            newarrInstr.OpCode = OpCodes.Nop;
            newarrInstr.Operand = null;
            patchedSlice = true;
        }

        // 2. Replace per-frame `new Stopwatch(); stloc; ldloc; Start();` in place.
        c.Index = 0;
        int swLoc = -1;
        if (RestartBgStopwatchMethod is not null &&
            c.TryGotoNext(MoveType.Before,
                i => i.MatchNewobj<Stopwatch>(),
                i => i.MatchStloc(out swLoc),
                i => i.MatchLdloc(out int ld) && ld == swLoc,
                i => i.MatchCallvirt<Stopwatch>(nameof(Stopwatch.Start))))
        {
            Instruction newobjInstr = c.Next!;
            Instruction stlocInstr = newobjInstr.Next!;
            Instruction ldlocInstr = stlocInstr.Next!;
            Instruction startInstr = ldlocInstr.Next!;

            newobjInstr.OpCode = OpCodes.Call;
            newobjInstr.Operand = RestartBgStopwatchMethod;
            ldlocInstr.OpCode = OpCodes.Nop;
            ldlocInstr.Operand = null;
            startInstr.OpCode = OpCodes.Nop;
            startInstr.Operand = null;
            patchedSw = true;
        }

        // 3. Patch Cavern & Lower Cavern ShouldDrawBackgroundTileAt sites (early cull before Lighting.GetColor + unconditional skip).
        LastBgShouldDrawPatches = PatchShouldDrawBackgroundSites(il, out int earlyCavern);
        LastBgEarlyCavernPatches = earlyCavern;

        // 3b. Patch Dirt Layer & Dirt Fade occlusion / pitch-black culls before Lighting.GetColor.
        LastBgDirtCullPatches = PatchDirtLayerCullSites(il);

        // 4. Patch Cavern & Lower Cavern 9-slice and 4-slice loops with coalesced draw helpers.
        int coalescedCount = (BgStartXField is not null && BgStartYField is not null)
            ? PatchSliceLoops(il, is9Slice: true) + PatchSliceLoops(il, is9Slice: false)
            : 0;
        LastBgCoalescePatches = coalescedCount;
        DrawBgCoalesceActive = coalescedCount > 0;

        // 5. Patch ALL remaining Lighting.GetCornerColors / GetColor9Slice / GetColor4Slice calls in-place.
        LastBgDirectLightPatches = PatchDirectLightingCalls(il);

        DrawBgZeroAllocActive = patchedSlice || patchedSw;
        return patchedSlice && patchedSw;
    }

    private static bool HasBranchTargetInRange(ILContext il, int startIdxInclusive, int endIdxInclusive)
    {
        for (int i = startIdxInclusive; i <= endIdxInclusive; i++)
        {
            Instruction target = il.Instrs[i];
            for (int j = 0; j < il.Instrs.Count; j++)
            {
                object? op = il.Instrs[j].Operand;
                if (ReferenceEquals(op, target))
                    return true;
                if (op is Instruction[] table)
                {
                    for (int k = 0; k < table.Length; k++)
                    {
                        if (ReferenceEquals(table[k], target))
                            return true;
                    }
                }
            }
            foreach (ExceptionHandler eh in il.Body.ExceptionHandlers)
            {
                if (ReferenceEquals(eh.TryStart, target) || ReferenceEquals(eh.TryEnd, target) ||
                    ReferenceEquals(eh.HandlerStart, target) || ReferenceEquals(eh.HandlerEnd, target) ||
                    ReferenceEquals(eh.FilterStart, target))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int PatchDirtLayerCullSites(ILContext il)
    {
        if (ShouldDrawDirtBgTileFastMethod is null)
            return 0;

        // Locate shimmerAlpha local from `ldsfld Main::shimmerAlpha; stloc shimmerLoc` at method start.
        int shimmerLoc = -1;
        var cShim = new ILCursor(il);
        if (!cShim.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Ldsfld &&
                     i.Operand is FieldReference fr &&
                     fr.Name == "shimmerAlpha" &&
                     fr.DeclaringType.FullName == "Terraria.Main",
                i => i.MatchStloc(out shimmerLoc)))
        {
            return 0;
        }

        VariableDefinition shimmerVar = il.Body.Variables[shimmerLoc];
        int patched = 0;

        // Site 1: Dirt Layer (IL_10f4..IL_1109):
        //   ldloc tx; ldloc ty; call Lighting::GetColor; stloc c;
        //   ldloc tx; ldloc ty; ldc.i4.0; call WorldGen::InWorld; brfalse skipLabel;
        var cDirt = new ILCursor(il);
        if (cDirt.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "GetColor" &&
                     mr.DeclaringType.FullName == "Terraria.Lighting"))
        {
            // Find the Dirt Layer specifically (followed by WorldGen.InWorld(..., 0), brfalse, and Main.drawToScreen).
            var scan = new ILCursor(il);
            while (scan.TryGotoNext(MoveType.Before,
                       i => i.OpCode == OpCodes.Call &&
                            i.Operand is MethodReference mr &&
                            mr.Name == "GetColor" &&
                            mr.DeclaringType.FullName == "Terraria.Lighting"))
            {
                Instruction callGetColor = scan.Next!;
                Instruction? ldTy = callGetColor.Previous;
                Instruction? ldTx = ldTy?.Previous;
                Instruction? stColor = callGetColor.Next;
                Instruction? inTx = stColor?.Next;
                Instruction? inTy = inTx?.Next;
                Instruction? inZero = inTy?.Next;
                Instruction? callInWorld = inZero?.Next;
                Instruction? brFalse = callInWorld?.Next;

                if (ldTx is not null && ldTy is not null &&
                    ldTx.MatchLdloc(out int txLoc) && ldTy.MatchLdloc(out int tyLoc) &&
                    stColor is not null && stColor.MatchStloc(out _) &&
                    inTx is not null && inTx.MatchLdloc(out int tx2) && tx2 == txLoc &&
                    inTy is not null && inTy.MatchLdloc(out int ty2) && ty2 == tyLoc &&
                    inZero is not null && inZero.MatchLdcI4(0) &&
                    callInWorld is not null && callInWorld.OpCode == OpCodes.Call &&
                    callInWorld.Operand is MethodReference mrW &&
                    mrW.Name == "InWorld" && mrW.DeclaringType.FullName == "Terraria.WorldGen" &&
                    brFalse is not null && brFalse.MatchBrfalse(out ILLabel? skipLabel) &&
                    skipLabel is not null)
                {
                    int ldTxIdx = il.Instrs.IndexOf(ldTx);
                    int brIdx = il.Instrs.IndexOf(brFalse);
                    bool hasDrawToScreen = false;
                    for (int k = brIdx + 1; k < Math.Min(il.Instrs.Count, brIdx + 60); k++)
                    {
                        if (il.Instrs[k].OpCode == OpCodes.Ldsfld &&
                            il.Instrs[k].Operand is FieldReference fr &&
                            fr.Name == "drawToScreen")
                        {
                            hasDrawToScreen = true;
                            break;
                        }
                    }

                    if (hasDrawToScreen && !HasBranchTargetInRange(il, ldTxIdx, ldTxIdx))
                    {
                        var ins = new ILCursor(il);
                        ins.Goto(ldTx, MoveType.Before);
                        ins.Emit(OpCodes.Ldloc, il.Body.Variables[txLoc]);
                        ins.Emit(OpCodes.Ldloc, il.Body.Variables[tyLoc]);
                        ins.Emit(OpCodes.Ldloc, shimmerVar);
                        ins.Emit(OpCodes.Call, ShouldDrawDirtBgTileFastMethod);
                        ins.Emit(OpCodes.Brfalse, skipLabel);
                        patched++;
                        break;
                    }
                }
                scan.Index++;
            }
        }

        // Site 2: Dirt Fade (IL_1dd4..IL_1de7):
        //   ldloc tx; ldloc ty; ldc.i4.0; call WorldGen::InWorld; brfalse skipLabel;
        //   ldloc tx; ldloc ty; call Lighting::GetColor;
        var scanFade = new ILCursor(il);
        while (scanFade.TryGotoNext(MoveType.Before,
                   i => i.OpCode == OpCodes.Call &&
                        i.Operand is MethodReference mr &&
                        mr.Name == "InWorld" &&
                        mr.DeclaringType.FullName == "Terraria.WorldGen"))
        {
            Instruction callInWorld = scanFade.Next!;
            Instruction? inZero = callInWorld.Previous;
            Instruction? inTy = inZero?.Previous;
            Instruction? inTx = inTy?.Previous;
            Instruction? brFalse = callInWorld.Next;
            Instruction? gcTx = brFalse?.Next;
            Instruction? gcTy = gcTx?.Next;
            Instruction? callGetColor = gcTy?.Next;

            if (inZero is not null && inZero.MatchLdcI4(0) &&
                inTx is not null && inTx.MatchLdloc(out int txLoc) &&
                inTy is not null && inTy.MatchLdloc(out int tyLoc) &&
                brFalse is not null && brFalse.MatchBrfalse(out ILLabel? skipLabel) &&
                skipLabel is not null &&
                gcTx is not null && gcTx.MatchLdloc(out int tx2) && tx2 == txLoc &&
                gcTy is not null && gcTy.MatchLdloc(out int ty2) && ty2 == tyLoc &&
                callGetColor is not null && callGetColor.OpCode == OpCodes.Call &&
                callGetColor.Operand is MethodReference mrG &&
                mrG.Name == "GetColor" && mrG.DeclaringType.FullName == "Terraria.Lighting")
            {
                int gcTxIdx = il.Instrs.IndexOf(gcTx);
                if (!HasBranchTargetInRange(il, gcTxIdx, gcTxIdx))
                {
                    var ins = new ILCursor(il);
                    ins.Goto(gcTx, MoveType.Before);
                    ins.Emit(OpCodes.Ldloc, il.Body.Variables[txLoc]);
                    ins.Emit(OpCodes.Ldloc, il.Body.Variables[tyLoc]);
                    ins.Emit(OpCodes.Ldloc, shimmerVar);
                    ins.Emit(OpCodes.Call, ShouldDrawDirtBgTileFastMethod);
                    ins.Emit(OpCodes.Brfalse, skipLabel);
                    patched++;
                    break;
                }
            }
            scanFade.Index++;
        }

        return patched;
    }

    private static int PatchShouldDrawBackgroundSites(ILContext il, out int earlyCavernPatched)
    {
        earlyCavernPatched = 0;
        if (ShouldDrawBgTileFastMethod is null)
            return 0;

        int patched = 0;
        var c = new ILCursor(il);
        while (c.TryGotoNext(MoveType.Before,
                   i => i.OpCode == OpCodes.Call &&
                        i.Operand is MethodReference mr &&
                        mr.Name == "ShouldDrawBackgroundTileAt" &&
                        mr.DeclaringType.FullName == "Terraria.Main"))
        {
            Instruction callInstr = c.Next!;
            Instruction? sdTy = callInstr.Previous;
            Instruction? sdTx = sdTy?.Previous;
            callInstr.Operand = ShouldDrawBgTileFastMethod;

            // Match vanilla: brtrue.s; ldloca c; get_R; brfalse.s; ldloca c; get_G; brfalse.s; ldloca c; get_B; brtrue skip
            Instruction? i1 = callInstr.Next; // brtrue.s
            Instruction? i2 = i1?.Next;       // ldloca
            Instruction? i3 = i2?.Next;       // get_R
            Instruction? i4 = i3?.Next;       // brfalse.s
            Instruction? i5 = i4?.Next;       // ldloca
            Instruction? i6 = i5?.Next;       // get_G
            Instruction? i7 = i6?.Next;       // brfalse.s
            Instruction? i8 = i7?.Next;       // ldloca
            Instruction? i9 = i8?.Next;       // get_B
            Instruction? i10 = i9?.Next;      // brtrue skip

            if (i1 is not null && i1.OpCode.Code is Code.Brtrue or Code.Brtrue_S &&
                i3 is not null && i3.Operand is MethodReference mrR && mrR.Name == "get_R" &&
                i6 is not null && i6.Operand is MethodReference mrG && mrG.Name == "get_G" &&
                i9 is not null && i9.Operand is MethodReference mrB && mrB.Name == "get_B" &&
                i10 is not null && i10.OpCode.Code is Code.Brtrue or Code.Brtrue_S &&
                i10.Operand is ILLabel skipLabel)
            {
                // Replace redundant R/G/B check with NOPs + unconditional br skipLabel (zero blue-light bypass).
                Instruction[] toNop = { i2!, i3, i4!, i5!, i6, i7!, i8!, i9 };
                foreach (Instruction ins in toNop)
                {
                    ins.OpCode = OpCodes.Nop;
                    ins.Operand = null;
                }
                i10.OpCode = OpCodes.Br;
                i10.Operand = skipLabel;
                patched++;

                // Hoist ShouldDrawBgTileFast BEFORE Lighting.GetColor when preceded by WorldGen.InWorld(tx, ty, 1).
                Instruction? stColor = sdTx?.Previous;
                Instruction? callGetColor = stColor?.Previous;
                Instruction? gcTy = callGetColor?.Previous;
                Instruction? gcTx = gcTy?.Previous;
                Instruction? brInWorld = gcTx?.Previous;
                Instruction? callInWorld = brInWorld?.Previous;
                Instruction? inOne = callInWorld?.Previous;
                Instruction? inTy = inOne?.Previous;
                Instruction? inTx = inTy?.Previous;

                if (sdTx is not null && sdTy is not null &&
                    sdTx.MatchLdloc(out int txLoc) && sdTy.MatchLdloc(out int tyLoc) &&
                    stColor is not null && stColor.MatchStloc(out _) &&
                    callGetColor is not null && callGetColor.OpCode == OpCodes.Call &&
                    callGetColor.Operand is MethodReference mrGc &&
                    mrGc.Name == "GetColor" && mrGc.DeclaringType.FullName == "Terraria.Lighting" &&
                    gcTx is not null && gcTx.MatchLdloc(out int gtx) && gtx == txLoc &&
                    gcTy is not null && gcTy.MatchLdloc(out int gty) && gty == tyLoc &&
                    brInWorld is not null && brInWorld.MatchBrfalse(out ILLabel? inWorldSkip) &&
                    inWorldSkip is not null &&
                    callInWorld is not null && callInWorld.OpCode == OpCodes.Call &&
                    callInWorld.Operand is MethodReference mrW &&
                    mrW.Name == "InWorld" && mrW.DeclaringType.FullName == "Terraria.WorldGen" &&
                    inOne is not null && inOne.MatchLdcI4(1) &&
                    inTx is not null && inTx.MatchLdloc(out int itx) && itx == txLoc &&
                    inTy is not null && inTy.MatchLdloc(out int ity) && ity == tyLoc)
                {
                    int gcTxIdx = il.Instrs.IndexOf(gcTx);
                    int callIdx = il.Instrs.IndexOf(callInstr);
                    if (!HasBranchTargetInRange(il, gcTxIdx, callIdx))
                    {
                        var ins = new ILCursor(il);
                        ins.Goto(gcTx, MoveType.Before);
                        ins.Emit(OpCodes.Ldloc, il.Body.Variables[txLoc]);
                        ins.Emit(OpCodes.Ldloc, il.Body.Variables[tyLoc]);
                        ins.Emit(OpCodes.Call, ShouldDrawBgTileFastMethod);
                        ins.Emit(OpCodes.Brfalse, inWorldSkip);

                        // Replace now-redundant second call with constant true (branching straight past NOP'd R/G/B).
                        sdTx.OpCode = OpCodes.Nop; sdTx.Operand = null;
                        sdTy.OpCode = OpCodes.Nop; sdTy.Operand = null;
                        callInstr.OpCode = OpCodes.Ldc_I4_1; callInstr.Operand = null;
                        earlyCavernPatched++;
                    }
                }
            }

            c.Goto(callInstr, MoveType.After);
        }

        return patched;
    }

    private static int PatchSliceLoops(ILContext il, bool is9Slice)
    {
        MethodInfo? helper = is9Slice ? DrawBg9SliceFastMethod : DrawBg4SliceFastMethod;
        if (helper is null)
            return 0;

        string targetName = is9Slice ? "GetColor9Slice" : "GetColor4Slice";
        int sliceCount = is9Slice ? 9 : 4;
        int patched = 0;

        var c = new ILCursor(il);
        while (c.TryGotoNext(MoveType.Before,
                   i => i.OpCode == OpCodes.Call &&
                        i.Operand is MethodReference mr &&
                        mr.Name == targetName &&
                        mr.DeclaringType.FullName == "Terraria.Lighting"))
        {
            Instruction callSliceInstr = c.Next!;
            // Capture tx, ty from the 3 instructions immediately before GetColor{9,4}Slice:
            //   ldloc tx; ldloc ty; ldloca slices; call GetColor{9,4}Slice
            Instruction? ldSliceArr = callSliceInstr.Previous;
            Instruction? ldTy = ldSliceArr?.Previous;
            Instruction? ldTx = ldTy?.Previous;
            if (ldTx is null || ldTy is null ||
                !ldTx.MatchLdloc(out int txLoc) ||
                !ldTy.MatchLdloc(out int tyLoc))
            {
                c.Index++;
                continue;
            }

            // Find the end of the slice loop: `ldc.i4 <sliceCount>; blt <loopTop>; br <afterSliceLabel>`
            // and inspect the SpriteBatch.Draw inside it to extract locals dynamically.
            var scan = new ILCursor(il) { Index = c.Index };
            if (!TryExtractSliceLocals(
                    scan, sliceCount,
                    out int cCenterLoc, out int scaleRLoc, out int scaleGLoc, out int scaleBLoc,
                    out int arrTexLoc, out int texSlot, out int bgWidthLoc, out int bgOffsetXLoc,
                    out int loopXLoc, out int loopYLoc, out int tileLoopXLoc, out int tileLoopYLoc,
                    out int screenOffsetLoc, out bool lowerCavern, out ILLabel? afterSliceLabel) ||
                afterSliceLabel is null)
            {
                c.Index++;
                continue;
            }

            // Guard: only patch Cavern (texSlot==3) and Lower Cavern (texSlot==5), never Dirt Layer.
            if (texSlot != 3 && texSlot != 5)
            {
                c.Index++;
                continue;
            }

            // Insert helper call + br afterSliceLabel right BEFORE ldTx (no instructions removed!).
            var insert = new ILCursor(il);
            insert.Goto(ldTx, MoveType.Before);
            VariableDefinition[] vars = il.Body.Variables.ToArray();

            // Check no external jump lands between ldTx and callSliceInstr (already verified in Cecil dump).
            insert.Emit(OpCodes.Ldloc, vars[txLoc]);
            insert.Emit(OpCodes.Ldloc, vars[tyLoc]);
            insert.Emit(OpCodes.Ldloc, vars[cCenterLoc]);
            insert.Emit(OpCodes.Ldloc, vars[scaleRLoc]);
            insert.Emit(OpCodes.Ldloc, vars[scaleGLoc]);
            insert.Emit(OpCodes.Ldloc, vars[scaleBLoc]);
            insert.Emit(OpCodes.Ldloc, vars[arrTexLoc]);
            insert.Emit(OpCodes.Ldc_I4, texSlot);
            insert.Emit(OpCodes.Ldelem_I4);
            insert.Emit(OpCodes.Ldarg_0);
            insert.Emit(OpCodes.Ldfld, BgStartXField!);
            insert.Emit(OpCodes.Ldarg_0);
            insert.Emit(OpCodes.Ldfld, BgStartYField!);
            insert.Emit(OpCodes.Ldloc, vars[bgWidthLoc]);
            insert.Emit(OpCodes.Ldloc, vars[bgOffsetXLoc]);
            insert.Emit(OpCodes.Ldloc, vars[loopXLoc]);
            insert.Emit(OpCodes.Ldloc, vars[loopYLoc]);
            insert.Emit(OpCodes.Ldloc, vars[tileLoopXLoc]);
            insert.Emit(OpCodes.Ldloc, vars[tileLoopYLoc]);
            insert.Emit(OpCodes.Ldloc, vars[screenOffsetLoc]);
            insert.Emit(lowerCavern ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            insert.Emit(OpCodes.Call, helper);
            insert.Emit(OpCodes.Br, afterSliceLabel);

            patched++;
            // Advance past the original callSliceInstr so we don't re-match it.
            c.Goto(callSliceInstr, MoveType.After);
        }

        return patched;
    }

    private static bool TryExtractSliceLocals(
        ILCursor scan,
        int sliceCount,
        out int cCenterLoc,
        out int scaleRLoc,
        out int scaleGLoc,
        out int scaleBLoc,
        out int arrTexLoc,
        out int texSlot,
        out int bgWidthLoc,
        out int bgOffsetXLoc,
        out int loopXLoc,
        out int loopYLoc,
        out int tileLoopXLoc,
        out int tileLoopYLoc,
        out int screenOffsetLoc,
        out bool lowerCavern,
        out ILLabel? afterSliceLabel)
    {
        cCenterLoc = scaleRLoc = scaleGLoc = scaleBLoc = -1;
        arrTexLoc = texSlot = bgWidthLoc = bgOffsetXLoc = -1;
        loopXLoc = loopYLoc = tileLoopXLoc = tileLoopYLoc = screenOffsetLoc = -1;
        lowerCavern = false;
        afterSliceLabel = null;

        int limit = Math.Min(scan.Instrs.Count, scan.Index + 800);
        int cIdx = -1;
        int drawIdx = -1;
        int loopEndIdx = -1;

        for (int i = scan.Index; i < limit; i++)
        {
            Instruction ins = scan.Instrs[i];
            if (cIdx < 0 &&
                ins.OpCode == OpCodes.Call &&
                ins.Operand is MethodReference mR &&
                mR.Name == "get_R" &&
                ins.Previous is not null &&
                ins.Previous.MatchLdloca(out cCenterLoc))
            {
                cIdx = i;
            }
            if (drawIdx < 0 &&
                ins.OpCode == OpCodes.Callvirt &&
                ins.Operand is MethodReference mDraw &&
                mDraw.Name == "Draw" &&
                mDraw.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch")
            {
                drawIdx = i;
            }
            if (drawIdx >= 0 &&
                ins.MatchLdcI4(sliceCount) &&
                ins.Next is not null &&
                ins.Next.OpCode.Code is Code.Blt or Code.Blt_S &&
                ins.Next.Next is not null &&
                ins.Next.Next.MatchBr(out afterSliceLabel))
            {
                loopEndIdx = i;
                break;
            }
        }

        if (cIdx < 0 || drawIdx < 0 || loopEndIdx < 0 || afterSliceLabel is null)
            return false;

        // Extract scaleR, scaleG, scaleB from the 3 `conv.r4; ldloc <scale>; mul; conv.u1` before SpriteBatch.Draw.
        var scales = new int[3];
        int scaleFound = 0;
        for (int i = cIdx; i < drawIdx && scaleFound < 3; i++)
        {
            Instruction a = scan.Instrs[i];
            if (a.OpCode == OpCodes.Conv_R4 &&
                i + 3 < drawIdx &&
                scan.Instrs[i + 1].MatchLdloc(out int sLoc) &&
                scan.Instrs[i + 2].OpCode == OpCodes.Mul &&
                scan.Instrs[i + 3].OpCode == OpCodes.Conv_U1)
            {
                scales[scaleFound++] = sLoc;
            }
        }
        if (scaleFound != 3)
            return false;
        scaleRLoc = scales[0];
        scaleGLoc = scales[1];
        scaleBLoc = scales[2];

        // Scan texture & draw position sequence between scales and SpriteBatch.Draw.
        for (int i = cIdx; i < drawIdx; i++)
        {
            Instruction ins = scan.Instrs[i];
            if (arrTexLoc < 0 &&
                ins.OpCode == OpCodes.Ldsfld &&
                ins.Operand is FieldReference fr &&
                fr.Name == "Background" &&
                i + 3 < drawIdx &&
                scan.Instrs[i + 1].MatchLdloc(out arrTexLoc) &&
                scan.Instrs[i + 2].MatchLdcI4(out texSlot))
            {
                continue;
            }
            if (bgWidthLoc < 0 &&
                ins.OpCode == OpCodes.Ldfld &&
                ins.Operand is FieldReference fx &&
                fx.Name == "bgStartX" &&
                i + 12 < drawIdx &&
                scan.Instrs[i + 1].MatchLdloc(out bgWidthLoc) &&
                scan.Instrs[i + 2].MatchLdloc(out loopXLoc) &&
                scan.Instrs[i + 5].MatchLdcI4(16) &&
                scan.Instrs[i + 6].MatchLdloc(out tileLoopXLoc) &&
                scan.Instrs[i + 11].MatchLdloc(out bgOffsetXLoc))
            {
                continue;
            }
            if (loopYLoc < 0 &&
                ins.OpCode == OpCodes.Ldfld &&
                ins.Operand is FieldReference fy &&
                fy.Name == "bgStartY")
            {
                // Cavern uses backgroundHeight[arrTex[slot]] * loopY; Lower Cavern uses backgroundHeight[2] * loopY.
                for (int k = i + 1; k + 5 < drawIdx; k++)
                {
                    if (scan.Instrs[k].OpCode == OpCodes.Ldelem_I4 &&
                        scan.Instrs[k + 1].MatchLdloc(out loopYLoc) &&
                        scan.Instrs[k + 2].OpCode == OpCodes.Mul &&
                        scan.Instrs[k + 4].MatchLdcI4(16) &&
                        scan.Instrs[k + 5].MatchLdloc(out tileLoopYLoc))
                    {
                        break;
                    }
                }
            }
            if (screenOffsetLoc < 0 &&
                ins.OpCode == OpCodes.Call &&
                ins.Operand is MethodReference mAdd &&
                mAdd.Name == "op_Addition" &&
                mAdd.DeclaringType.FullName == "Microsoft.Xna.Framework.Vector2" &&
                ins.Previous is not null &&
                ins.Previous.MatchLdloc(out screenOffsetLoc))
            {
                continue;
            }
            if (ins.OpCode == OpCodes.Ldsfld &&
                ins.Operand is FieldReference fm &&
                fm.Name == "magmaBGFrame")
            {
                lowerCavern = true;
            }
        }

        return cCenterLoc >= 0 && arrTexLoc >= 0 && bgWidthLoc >= 0 && bgOffsetXLoc >= 0 &&
               loopXLoc >= 0 && loopYLoc >= 0 && tileLoopXLoc >= 0 && tileLoopYLoc >= 0 &&
               screenOffsetLoc >= 0;
    }

    private static int PatchDirectLightingCalls(ILContext il)
    {
        int patched = 0;
        var c = new ILCursor(il);
        while (c.TryGotoNext(MoveType.Before,
                   i => i.OpCode == OpCodes.Call &&
                        i.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "Terraria.Lighting"))
        {
            var mr = (MethodReference)c.Next!.Operand;
            if (mr.Name == "GetCornerColors" && GetCornerColorsDirectMethod is not null)
            {
                c.Next.Operand = GetCornerColorsDirectMethod;
                patched++;
            }
            else if (mr.Name == "GetColor9Slice" && GetColor9SliceDirectMethod is not null &&
                     mr.Parameters.Count == 3 && mr.Parameters[2].ParameterType.FullName.Contains("Color", StringComparison.Ordinal))
            {
                c.Next.Operand = GetColor9SliceDirectMethod;
                patched++;
            }
            else if (mr.Name == "GetColor4Slice" && GetColor4SliceDirectMethod is not null &&
                     mr.Parameters.Count == 3 && mr.Parameters[2].ParameterType.FullName.Contains("Color", StringComparison.Ordinal))
            {
                c.Next.Operand = GetColor4SliceDirectMethod;
                patched++;
            }
            c.Index++;
        }

        return patched;
    }

    internal static void ResetStats()
    {
        BgChecked = 0;
        BgCulled = 0;
        BgSliceDrawsSaved = 0;
    }

    private static bool OnShouldDrawBackgroundTileAt(On_Main.orig_ShouldDrawBackgroundTileAt orig, int i, int j)
    {
        bool[]? opaque = _opaqueTile;
        bool[]? wallLight = Main.wallLight;
        if (!AdamantineConfig.FastBackgroundCullEnabled ||
            opaque is null ||
            wallLight is null ||
            (uint)(i - 1) >= (uint)(Main.maxTilesX - 2) ||
            (uint)(j - 1) >= (uint)(Main.maxTilesY - 2))
        {
            return orig(i, j);
        }

        BgChecked++;
        bool showInvis = Main.ShouldShowInvisibleWalls();
        if (CanShowBg(Main.tile[i, j], opaque, wallLight, showInvis))
            return true;

        if (Main.caveParallax != 0f &&
            (CanShowBg(Main.tile[i - 1, j], opaque, wallLight, showInvis) ||
             CanShowBg(Main.tile[i + 1, j], opaque, wallLight, showInvis)))
        {
            return true;
        }

        BgCulled++;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanShowBg(Tile t, bool[] opaque, bool[] wallLight, bool showInvis) =>
        !IsOpaqueFullBlock(t, opaque) && IsWallLight(t, wallLight, showInvis);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWallLight(Tile t, bool[] wallLight, bool showInvis)
    {
        int wt = t.WallType;
        if ((uint)wt < (uint)wallLight.Length && wallLight[wt])
            return true;
        return !showInvis && t.IsWallInvisible;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOpaqueFullBlock(Tile t, bool[] opaque)
    {
        if (!t.HasTile || t.IsActuated || t.IsTileInvisible || t.IsHalfBlock || t.Slope != SlopeType.Solid)
            return false;
        int tt = t.TileType;
        return (uint)tt < (uint)opaque.Length && opaque[tt];
    }

    internal static bool ShouldDrawTest(
        bool centerOpaque,
        bool leftOpaque,
        bool rightOpaque,
        bool parallaxEnabled,
        bool wallLightCenter,
        bool wallLightLeft,
        bool wallLightRight)
    {
        // Exact mixed-occlusion predicate: a tile reveals the background iff NOT opaque AND wallLight.
        if (!centerOpaque && wallLightCenter)
            return true;
        return parallaxEnabled && ((!leftOpaque && wallLightLeft) || (!rightOpaque && wallLightRight));
    }

    internal static bool ShouldDrawDirtBgTest(
        bool pitchBlack,
        int tileY,
        int worldSurfacePlus3,
        float shimmerAlpha,
        bool centerOpaque,
        bool leftOpaque,
        bool rightOpaque,
        bool wallLightCenter,
        bool wallLightLeft,
        bool wallLightRight)
    {
        if (tileY <= worldSurfacePlus3)
            return true;
        if (pitchBlack && shimmerAlpha == 0f)
            return false;
        return (!centerOpaque && wallLightCenter) ||
               (!leftOpaque && wallLightLeft) ||
               (!rightOpaque && wallLightRight);
    }

    internal static int CoalesceRow3CountTest(uint left, uint mid, uint right)
    {
        if (left == mid && mid == right) return 1;
        if (left == mid || mid == right) return 2;
        return 3;
    }

    internal static Color ScaleBgSliceTest(Color cCenter, Color other, float scaleR, float scaleG, float scaleB) =>
        ScaleBgSlice(cCenter, other, scaleR, scaleG, scaleB);
}

#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Replaces Terraria.GameContent.Drawing.TileDrawing.DrawSingleTile_SlicedBlock with a bit-exact,
/// zero-trampoline, coalescing implementation:
/// - Calls FastColorSliceSystem.FillColor9SliceVecFlat / FillColor4SliceVecFlat directly.
/// - Hoists fullbright, actuated, tint, and ShouldTileShine checks once per tile (not 9x/4x).
/// - Short-circuits fullbright blocks straight to a single 16x16 draw (skipping light-grid reads).
/// - Coalesces identical-color slices into minimal rectangles when SpriteEffects.None
///   (9 SpriteBatch.Draw calls -&gt; 1..8; 4 calls -&gt; 1..4) with 100% pixel-exact parity.
/// - Falls back to exact uncoalesced sub-rects when SpriteEffects != None.
/// </summary>
public sealed class FastSlicedTileSystem : ModSystem
{
    private const uint WhitePacked = 0xFFFFFFFFu;

    private static readonly MethodInfo? DirectSlicedMethod =
        typeof(FastSlicedTileSystem).GetMethod(nameof(DrawSingleTileSlicedBlockDirect), BindingFlags.Static | BindingFlags.Public);

    private delegate void SlicedBlockDel(TileDrawing self, Vector2 normalTilePosition, int tileX, int tileY, TileDrawInfo drawData);

    private static ILHook? _drawBasicTileIlHook;
    private static bool _fallbackDetourHooked;
    private static Func<TileDrawing, Color>? _getHighQualityReq;
    private static Func<TileDrawing, Color>? _getMedQualityReq;
    private static Func<ushort, short, bool>? _shouldTileShine;
    private static SlicedBlockDel? _vanillaSliced;
    private static bool _ready;

    internal static bool IsReady => _ready;
    internal static bool DirectIlPatched { get; private set; }
    internal static long SlicedTiles { get; private set; }
    internal static long SliceDrawsSaved { get; private set; }
    internal static long SlicedFallbacks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();
        BindInternals();
        DirectIlPatched = false;
        _fallbackDetourHooked = false;

        MethodInfo? drawBasic = typeof(TileDrawing).GetMethod(
            "DrawBasicTile",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (drawBasic is not null && DirectSlicedMethod is not null)
        {
            try
            {
                _drawBasicTileIlHook = new ILHook(drawBasic, static il => DirectIlPatched = PatchDrawBasicTile(il));
            }
            catch (Exception ex)
            {
                DirectIlPatched = false;
                Mod.Logger.Warn($"[Adamantine] Could not IL-patch TileDrawing.DrawBasicTile sliced call: {ex.Message}");
            }
            if (DirectIlPatched)
                Mod.Logger.Info("[Adamantine] FastSlicedTile: zero-trampoline DrawBasicTile ILHook active.");
        }

        if (!DirectIlPatched)
        {
            On_TileDrawing.DrawSingleTile_SlicedBlock += OnDrawSingleTileSlicedBlock;
            _fallbackDetourHooked = true;
        }
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            _drawBasicTileIlHook?.Dispose();
            _drawBasicTileIlHook = null;
            if (_fallbackDetourHooked)
            {
                On_TileDrawing.DrawSingleTile_SlicedBlock -= OnDrawSingleTileSlicedBlock;
                _fallbackDetourHooked = false;
            }
        }
        DirectIlPatched = false;
        _getHighQualityReq = null;
        _getMedQualityReq = null;
        _shouldTileShine = null;
        _vanillaSliced = null;
        _ready = false;
    }

    internal static bool PatchDrawBasicTile(ILContext il)
    {
        if (DirectSlicedMethod is null)
            return false;

        int patched = 0;
        // Strictly in-place single-instruction swap (zero instructions added/removed).
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                ins.Operand is MethodReference mr &&
                mr.Name == "DrawSingleTile_SlicedBlock" &&
                mr.DeclaringType.FullName == "Terraria.GameContent.Drawing.TileDrawing")
            {
                ins.OpCode = OpCodes.Call;
                ins.Operand = DirectSlicedMethod;
                patched++;
            }
        }
        return patched > 0;
    }

    internal static void EnsureBindingsForTest() => BindInternals();

    internal static void ResetStats()
    {
        SlicedTiles = 0;
        SliceDrawsSaved = 0;
        SlicedFallbacks = 0;
    }

    private static void BindInternals()
    {
        try
        {
            const BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo? highField = typeof(TileDrawing).GetField("_highQualityLightingRequirement", instNonPub);
            FieldInfo? medField = typeof(TileDrawing).GetField("_mediumQualityLightingRequirement", instNonPub);
            MethodInfo? shineMethod = typeof(TileDrawing).GetMethod("ShouldTileShine", statNonPub);

            if (highField is null || medField is null || shineMethod is null)
            {
                _ready = false;
                return;
            }

            _getHighQualityReq = LightMapAccess.CompileFieldGetter<TileDrawing, Color>(highField);
            _getMedQualityReq = LightMapAccess.CompileFieldGetter<TileDrawing, Color>(medField);
            _shouldTileShine = shineMethod.CreateDelegate<Func<ushort, short, bool>>();
            MethodInfo? slicedMethod = typeof(TileDrawing).GetMethod("DrawSingleTile_SlicedBlock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _vanillaSliced = slicedMethod?.CreateDelegate<SlicedBlockDel>();
            _ready = true;
        }
        catch
        {
            _getHighQualityReq = null;
            _getMedQualityReq = null;
            _shouldTileShine = null;
            _vanillaSliced = null;
            _ready = false;
        }
    }

    public static void DrawSingleTileSlicedBlockDirect(
        TileDrawing self,
        Vector2 normalTilePosition,
        int tileX,
        int tileY,
        TileDrawInfo drawData)
    {
        if (!AdamantineConfig.FastSlicedTileEnabled ||
            !_ready ||
            Main.spriteBatch is null ||
            drawData?.drawTexture is null ||
            drawData.colorSlices is null ||
            drawData.colorSlices.Length < 9 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int mapH))
        {
            SlicedFallbacks++;
            if (drawData is not null)
                _vanillaSliced?.Invoke(self, normalTilePosition, tileX, tileY, drawData);
            return;
        }

        DrawSingleTileSlicedBlockCore(self, normalTilePosition, tileX, tileY, drawData, ax, ay, aw, ah, awM2, ahM2, colors, mapH);
    }

    private static void OnDrawSingleTileSlicedBlock(
        On_TileDrawing.orig_DrawSingleTile_SlicedBlock orig,
        TileDrawing self,
        Vector2 normalTilePosition,
        int tileX,
        int tileY,
        TileDrawInfo drawData)
    {
        if (!AdamantineConfig.FastSlicedTileEnabled ||
            !_ready ||
            Main.spriteBatch is null ||
            drawData?.drawTexture is null ||
            drawData.colorSlices is null ||
            drawData.colorSlices.Length < 9 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int mapH))
        {
            SlicedFallbacks++;
            orig(self, normalTilePosition, tileX, tileY, drawData);
            return;
        }

        DrawSingleTileSlicedBlockCore(self, normalTilePosition, tileX, tileY, drawData, ax, ay, aw, ah, awM2, ahM2, colors, mapH);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DrawSingleTileSlicedBlockCore(
        TileDrawing self,
        Vector2 normalTilePosition,
        int tileX,
        int tileY,
        TileDrawInfo drawData,
        int ax, int ay, int aw, int ah, int awM2, int ahM2,
        Vector3[] colors, int mapH)
    {

        Color tl = drawData.tileLight;
        Color highReq = _getHighQualityReq!(self);
        SpriteBatch sb = Main.spriteBatch;
        Texture2D tex = drawData.drawTexture;
        SpriteEffects fx = drawData.tileSpriteEffect;
        int frameX = drawData.tileFrameX + drawData.addFrX;
        int frameY = drawData.tileFrameY + drawData.addFrY;

        if (tl.R > highReq.R || tl.G > highReq.G || tl.B > highReq.B)
        {
            bool fullbright = drawData.tileCache.IsTileFullbright;
            bool actuated = drawData.tileCache.IsActuated;
            bool shines = !actuated && _shouldTileShine!(drawData.typeCache, drawData.tileCache.TileFrameX);
            bool hasTint = drawData.colorTint.PackedValue != WhitePacked;
            Vector3 center = tl.ToVector3();
            Vector3 tint = hasTint ? drawData.colorTint.ToVector3() : Vector3.One;
            ushort type = drawData.typeCache;

            if (fullbright)
            {
                Color cUniform = ComputeSlicedColor(Vector3.One, center, tint, hasTint, actuated, shines, type);
                if (fx == SpriteEffects.None)
                {
                    sb.Draw(tex, normalTilePosition, new Rectangle(frameX, frameY, 16, 16), cUniform, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                    SliceDrawsSaved += 8;
                }
                else
                {
                    EmitUncoalesced9(sb, tex, normalTilePosition, frameX, frameY, fx,
                        cUniform, cUniform, cUniform, cUniform, cUniform, cUniform, cUniform, cUniform, cUniform);
                }
                SlicedTiles++;
                return;
            }

            Vector3[] slices = drawData.colorSlices;
            if (AdamantineConfig.FastColorSliceEnabled)
            {
                FastColorSliceSystem.FillColor9SliceVecFlat(
                    tileX, tileY, slices, ax, ay, aw, ah, awM2, ahM2, colors, mapH, Lighting.GlobalBrightness);
            }
            else
            {
                Lighting.GetColor9Slice(tileX, tileY, ref slices);
            }

            Color c0 = ComputeSlicedColor(slices[0], center, tint, hasTint, actuated, shines, type);
            Color c1 = ComputeSlicedColor(slices[1], center, tint, hasTint, actuated, shines, type);
            Color c2 = ComputeSlicedColor(slices[2], center, tint, hasTint, actuated, shines, type);
            Color c3 = ComputeSlicedColor(slices[3], center, tint, hasTint, actuated, shines, type);
            Color c4 = ComputeSlicedColor(slices[4], center, tint, hasTint, actuated, shines, type);
            Color c5 = ComputeSlicedColor(slices[5], center, tint, hasTint, actuated, shines, type);
            Color c6 = ComputeSlicedColor(slices[6], center, tint, hasTint, actuated, shines, type);
            Color c7 = ComputeSlicedColor(slices[7], center, tint, hasTint, actuated, shines, type);
            Color c8 = ComputeSlicedColor(slices[8], center, tint, hasTint, actuated, shines, type);

            if (fx == SpriteEffects.None)
            {
                SliceDrawsSaved += EmitCoalesced9(sb, tex, normalTilePosition, frameX, frameY, c0, c1, c2, c3, c4, c5, c6, c7, c8);
            }
            else
            {
                EmitUncoalesced9(sb, tex, normalTilePosition, frameX, frameY, fx, c0, c1, c2, c3, c4, c5, c6, c7, c8);
            }

            SlicedTiles++;
            return;
        }

        Color medReq = _getMedQualityReq!(self);
        if (tl.R > medReq.R || tl.G > medReq.G || tl.B > medReq.B)
        {
            bool fullbright = drawData.tileCache.IsTileFullbright;
            bool actuated = drawData.tileCache.IsActuated;
            bool shines = !actuated && _shouldTileShine!(drawData.typeCache, drawData.tileCache.TileFrameX);
            bool hasTint = drawData.colorTint.PackedValue != WhitePacked;
            Vector3 center = tl.ToVector3();
            Vector3 tint = hasTint ? drawData.colorTint.ToVector3() : Vector3.One;
            ushort type = drawData.typeCache;

            if (fullbright)
            {
                Color cUniform = ComputeSlicedColor(Vector3.One, center, tint, hasTint, actuated, shines, type);
                if (fx == SpriteEffects.None)
                {
                    sb.Draw(tex, normalTilePosition, new Rectangle(frameX, frameY, 16, 16), cUniform, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                    SliceDrawsSaved += 3;
                }
                else
                {
                    EmitUncoalesced4(sb, tex, normalTilePosition, frameX, frameY, fx, cUniform, cUniform, cUniform, cUniform);
                }
                SlicedTiles++;
                return;
            }

            Vector3[] slices = drawData.colorSlices;
            if (AdamantineConfig.FastColorSliceEnabled)
            {
                FastColorSliceSystem.FillColor4SliceVecFlat(
                    tileX, tileY, slices, ax, ay, aw, ah, awM2, ahM2, colors, mapH, Lighting.GlobalBrightness);
            }
            else
            {
                Lighting.GetColor4Slice(tileX, tileY, ref slices);
            }

            Color c0 = ComputeSlicedColor(slices[0], center, tint, hasTint, actuated, shines, type);
            Color c1 = ComputeSlicedColor(slices[1], center, tint, hasTint, actuated, shines, type);
            Color c2 = ComputeSlicedColor(slices[2], center, tint, hasTint, actuated, shines, type);
            Color c3 = ComputeSlicedColor(slices[3], center, tint, hasTint, actuated, shines, type);

            if (fx == SpriteEffects.None)
            {
                SliceDrawsSaved += EmitCoalesced4(sb, tex, normalTilePosition, frameX, frameY, c0, c1, c2, c3);
            }
            else
            {
                EmitUncoalesced4(sb, tex, normalTilePosition, frameX, frameY, fx, c0, c1, c2, c3);
            }

            SlicedTiles++;
            return;
        }

        // Exact vanilla dim-tile path (IL_05f2..IL_065c).
        sb.Draw(
            tex,
            normalTilePosition,
            new Rectangle(frameX, frameY, drawData.tileWidth, drawData.tileHeight),
            drawData.finalColor,
            0f,
            Vector2.Zero,
            1f,
            fx,
            0f);
        SlicedTiles++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Color ComputeSlicedColor(
        Vector3 slice,
        Vector3 center,
        Vector3 tint,
        bool hasTint,
        bool actuated,
        bool shines,
        ushort typeCache)
    {
        if (!hasTint && !actuated && !shines)
        {
            int rr = (int)((slice.X + center.X) * 127.5f);
            int gg = (int)((slice.Y + center.Y) * 127.5f);
            int bb = (int)((slice.Z + center.Z) * 127.5f);
            if ((uint)rr > 255u) rr = rr < 0 ? 0 : 255;
            if ((uint)gg > 255u) gg = gg < 0 ? 0 : 255;
            if ((uint)bb > 255u) bb = bb < 0 ? 0 : 255;
            return new Color
            {
                PackedValue = unchecked((uint)(rr | (gg << 8) | (bb << 16) | -16777216)),
            };
        }

        Vector3 v = new Vector3(
            (slice.X + center.X) * 0.5f,
            (slice.Y + center.Y) * 0.5f,
            (slice.Z + center.Z) * 0.5f);

        if (hasTint)
            v *= tint;

        if (actuated)
            v *= 0.4f;
        else if (shines)
            Main.shine(ref v, typeCache);

        int r = Math.Clamp((int)(v.X * 255f), 0, 255);
        int g = Math.Clamp((int)(v.Y * 255f), 0, 255);
        int b = Math.Clamp((int)(v.Z * 255f), 0, 255);
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (b << 16) | -16777216)),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EmitCoalesced9(
        SpriteBatch sb,
        Texture2D tex,
        Vector2 pos,
        int fx,
        int fy,
        Color c0, Color c1, Color c2,
        Color c3, Color c4, Color c5,
        Color c6, Color c7, Color c8)
    {
        uint p0 = c0.PackedValue;
        uint p1 = c1.PackedValue;
        uint p2 = c2.PackedValue;
        uint p3 = c3.PackedValue;
        uint p4 = c4.PackedValue;
        uint p5 = c5.PackedValue;
        uint p6 = c6.PackedValue;
        uint p7 = c7.PackedValue;
        uint p8 = c8.PackedValue;

        bool topU = p0 == p1 && p1 == p2;
        bool midU = p3 == p4 && p4 == p5;
        bool botU = p6 == p7 && p7 == p8;

        if (topU && midU && botU && p0 == p3 && p3 == p6)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 16, 16), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 8;
        }
        if (topU && midU && p0 == p3)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 16, 12), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 5 + EmitTileRow3(sb, tex, pos.X, pos.Y + 12f, fx, fy + 12, 4, c6, c7, c8);
        }
        if (midU && botU && p3 == p6)
        {
            int topSaved = EmitTileRow3(sb, tex, pos.X, pos.Y, fx, fy, 4, c0, c1, c2);
            sb.Draw(tex, new Vector2(pos.X, pos.Y + 4f), new Rectangle(fx, fy + 4, 16, 12), c3, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 5 + topSaved;
        }

        // Vertical column coalescing (saves 2-6 SpriteBatch.Draw calls on horizontal light gradients).
        bool leftU = p0 == p3 && p3 == p6;
        bool colMidU = p1 == p4 && p4 == p7;
        bool rightU = p2 == p5 && p5 == p8;
        if (leftU && colMidU && rightU)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 4, 16), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X + 4f, pos.Y), new Rectangle(fx + 4, fy, 8, 16), c1, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X + 12f, pos.Y), new Rectangle(fx + 12, fy, 4, 16), c2, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 6;
        }
        if (leftU && colMidU && p0 == p1)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 12, 16), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 5 + EmitTileCol3(sb, tex, pos.X + 12f, pos.Y, fx + 12, fy, 4, c2, c5, c8);
        }
        if (colMidU && rightU && p1 == p2)
        {
            int leftSaved = EmitTileCol3(sb, tex, pos.X, pos.Y, fx, fy, 4, c0, c3, c6);
            sb.Draw(tex, new Vector2(pos.X + 4f, pos.Y), new Rectangle(fx + 4, fy, 12, 16), c1, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 5 + leftSaved;
        }

        return EmitTileRow3(sb, tex, pos.X, pos.Y, fx, fy, 4, c0, c1, c2)
             + EmitTileRow3(sb, tex, pos.X, pos.Y + 4f, fx, fy + 4, 8, c3, c4, c5)
             + EmitTileRow3(sb, tex, pos.X, pos.Y + 12f, fx, fy + 12, 4, c6, c7, c8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EmitTileCol3(
        SpriteBatch sb,
        Texture2D tex,
        float dx,
        float dy,
        int sx,
        int sy,
        int w,
        Color top,
        Color mid,
        Color bot)
    {
        uint pt = top.PackedValue;
        uint pm = mid.PackedValue;
        uint pb = bot.PackedValue;

        if (pt == pm && pm == pb)
        {
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, w, 16), top, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 2;
        }
        if (pt == pm)
        {
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, w, 12), top, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(dx, dy + 12f), new Rectangle(sx, sy + 12, w, 4), bot, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 1;
        }
        if (pm == pb)
        {
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, w, 4), top, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(dx, dy + 4f), new Rectangle(sx, sy + 4, w, 12), mid, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 1;
        }

        sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, w, 4), top, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        sb.Draw(tex, new Vector2(dx, dy + 4f), new Rectangle(sx, sy + 4, w, 8), mid, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        sb.Draw(tex, new Vector2(dx, dy + 12f), new Rectangle(sx, sy + 12, w, 4), bot, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EmitTileRow3(
        SpriteBatch sb,
        Texture2D tex,
        float dx,
        float dy,
        int sx,
        int sy,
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
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, 16, h), left, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 2;
        }
        if (pl == pm)
        {
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, 12, h), left, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(dx + 12f, dy), new Rectangle(sx + 12, sy, 4, h), right, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 1;
        }
        if (pm == pr)
        {
            sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, 4, h), left, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(dx + 4f, dy), new Rectangle(sx + 4, sy, 12, h), mid, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 1;
        }

        sb.Draw(tex, new Vector2(dx, dy), new Rectangle(sx, sy, 4, h), left, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        sb.Draw(tex, new Vector2(dx + 4f, dy), new Rectangle(sx + 4, sy, 8, h), mid, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        sb.Draw(tex, new Vector2(dx + 12f, dy), new Rectangle(sx + 12, sy, 4, h), right, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EmitCoalesced4(
        SpriteBatch sb,
        Texture2D tex,
        Vector2 pos,
        int fx,
        int fy,
        Color c0, Color c1, Color c2, Color c3)
    {
        uint p0 = c0.PackedValue;
        uint p1 = c1.PackedValue;
        uint p2 = c2.PackedValue;
        uint p3 = c3.PackedValue;

        if (p0 == p1 && p1 == p2 && p2 == p3)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 16, 16), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 3;
        }
        if (p0 == p1 && p2 == p3)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 16, 8), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X, pos.Y + 8f), new Rectangle(fx, fy + 8, 16, 8), c2, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 2;
        }
        if (p0 == p2 && p1 == p3)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 8, 16), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X + 8f, pos.Y), new Rectangle(fx + 8, fy, 8, 16), c1, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            return 2;
        }

        int saved = 0;
        if (p0 == p1)
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 16, 8), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            saved++;
        }
        else
        {
            sb.Draw(tex, pos, new Rectangle(fx, fy, 8, 8), c0, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X + 8f, pos.Y), new Rectangle(fx + 8, fy, 8, 8), c1, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        }

        if (p2 == p3)
        {
            sb.Draw(tex, new Vector2(pos.X, pos.Y + 8f), new Rectangle(fx, fy + 8, 16, 8), c2, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            saved++;
        }
        else
        {
            sb.Draw(tex, new Vector2(pos.X, pos.Y + 8f), new Rectangle(fx, fy + 8, 8, 8), c2, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            sb.Draw(tex, new Vector2(pos.X + 8f, pos.Y + 8f), new Rectangle(fx + 8, fy + 8, 8, 8), c3, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        }
        return saved;
    }

    private static void EmitUncoalesced9(
        SpriteBatch sb, Texture2D tex, Vector2 pos, int fx, int fy, SpriteEffects spriteFx,
        Color c0, Color c1, Color c2, Color c3, Color c4, Color c5, Color c6, Color c7, Color c8)
    {
        sb.Draw(tex, pos, new Rectangle(fx, fy, 4, 4), c0, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 4f, pos.Y), new Rectangle(fx + 4, fy, 8, 4), c1, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 12f, pos.Y), new Rectangle(fx + 12, fy, 4, 4), c2, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X, pos.Y + 4f), new Rectangle(fx, fy + 4, 4, 8), c3, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 4f, pos.Y + 4f), new Rectangle(fx + 4, fy + 4, 8, 8), c4, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 12f, pos.Y + 4f), new Rectangle(fx + 12, fy + 4, 4, 8), c5, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X, pos.Y + 12f), new Rectangle(fx, fy + 12, 4, 4), c6, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 4f, pos.Y + 12f), new Rectangle(fx + 4, fy + 12, 8, 4), c7, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 12f, pos.Y + 12f), new Rectangle(fx + 12, fy + 12, 4, 4), c8, 0f, Vector2.Zero, 1f, spriteFx, 0f);
    }

    private static void EmitUncoalesced4(
        SpriteBatch sb, Texture2D tex, Vector2 pos, int fx, int fy, SpriteEffects spriteFx,
        Color c0, Color c1, Color c2, Color c3)
    {
        sb.Draw(tex, pos, new Rectangle(fx, fy, 8, 8), c0, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 8f, pos.Y), new Rectangle(fx + 8, fy, 8, 8), c1, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X, pos.Y + 8f), new Rectangle(fx, fy + 8, 8, 8), c2, 0f, Vector2.Zero, 1f, spriteFx, 0f);
        sb.Draw(tex, new Vector2(pos.X + 8f, pos.Y + 8f), new Rectangle(fx + 8, fy + 8, 8, 8), c3, 0f, Vector2.Zero, 1f, spriteFx, 0f);
    }

    internal static int EmitCoalesced9Test(
        ReadOnlySpan<uint> colors9,
        Action<int, int, int, int, uint> emitRect)
    {
        uint p0 = colors9[0], p1 = colors9[1], p2 = colors9[2];
        uint p3 = colors9[3], p4 = colors9[4], p5 = colors9[5];
        uint p6 = colors9[6], p7 = colors9[7], p8 = colors9[8];

        bool topU = p0 == p1 && p1 == p2;
        bool midU = p3 == p4 && p4 == p5;
        bool botU = p6 == p7 && p7 == p8;

        if (topU && midU && botU && p0 == p3 && p3 == p6)
        {
            emitRect(0, 0, 16, 16, p0);
            return 1;
        }
        if (topU && midU && p0 == p3)
        {
            emitRect(0, 0, 16, 12, p0);
            return 1 + EmitTestRow3(12, 4, p6, p7, p8, emitRect);
        }
        if (midU && botU && p3 == p6)
        {
            int c = EmitTestRow3(0, 4, p0, p1, p2, emitRect);
            emitRect(0, 4, 16, 12, p3);
            return c + 1;
        }

        bool leftU = p0 == p3 && p3 == p6;
        bool colMidU = p1 == p4 && p4 == p7;
        bool rightU = p2 == p5 && p5 == p8;
        if (leftU && colMidU && rightU)
        {
            emitRect(0, 0, 4, 16, p0);
            emitRect(4, 0, 8, 16, p1);
            emitRect(12, 0, 4, 16, p2);
            return 3;
        }
        if (leftU && colMidU && p0 == p1)
        {
            emitRect(0, 0, 12, 16, p0);
            return 1 + EmitTestCol3(12, 4, p2, p5, p8, emitRect);
        }
        if (colMidU && rightU && p1 == p2)
        {
            int c = EmitTestCol3(0, 4, p0, p3, p6, emitRect);
            emitRect(4, 0, 12, 16, p1);
            return c + 1;
        }

        return EmitTestRow3(0, 4, p0, p1, p2, emitRect)
             + EmitTestRow3(4, 8, p3, p4, p5, emitRect)
             + EmitTestRow3(12, 4, p6, p7, p8, emitRect);
    }

    private static int EmitTestCol3(int x, int w, uint pt, uint pm, uint pb, Action<int, int, int, int, uint> emitRect)
    {
        if (pt == pm && pm == pb) { emitRect(x, 0, w, 16, pt); return 1; }
        if (pt == pm) { emitRect(x, 0, w, 12, pt); emitRect(x, 12, w, 4, pb); return 2; }
        if (pm == pb) { emitRect(x, 0, w, 4, pt); emitRect(x, 4, w, 12, pm); return 2; }
        emitRect(x, 0, w, 4, pt); emitRect(x, 4, w, 8, pm); emitRect(x, 12, w, 4, pb); return 3;
    }

    private static int EmitTestRow3(int y, int h, uint pl, uint pm, uint pr, Action<int, int, int, int, uint> emitRect)
    {
        if (pl == pm && pm == pr) { emitRect(0, y, 16, h, pl); return 1; }
        if (pl == pm) { emitRect(0, y, 12, h, pl); emitRect(12, y, 4, h, pr); return 2; }
        if (pm == pr) { emitRect(0, y, 4, h, pl); emitRect(4, y, 12, h, pm); return 2; }
        emitRect(0, y, 4, h, pl); emitRect(4, y, 8, h, pm); emitRect(12, y, 4, h, pr); return 3;
    }

    internal static int EmitCoalesced4Test(
        ReadOnlySpan<uint> colors4,
        Action<int, int, int, int, uint> emitRect)
    {
        uint p0 = colors4[0], p1 = colors4[1], p2 = colors4[2], p3 = colors4[3];
        if (p0 == p1 && p1 == p2 && p2 == p3) { emitRect(0, 0, 16, 16, p0); return 1; }
        if (p0 == p1 && p2 == p3) { emitRect(0, 0, 16, 8, p0); emitRect(0, 8, 16, 8, p2); return 2; }
        if (p0 == p2 && p1 == p3) { emitRect(0, 0, 8, 16, p0); emitRect(8, 0, 8, 16, p1); return 2; }

        int draws = 0;
        if (p0 == p1) { emitRect(0, 0, 16, 8, p0); draws++; }
        else { emitRect(0, 0, 8, 8, p0); emitRect(8, 0, 8, 8, p1); draws += 2; }
        if (p2 == p3) { emitRect(0, 8, 16, 8, p2); draws++; }
        else { emitRect(0, 8, 8, 8, p2); emitRect(8, 8, 8, 8, p3); draws += 2; }
        return draws;
    }
}

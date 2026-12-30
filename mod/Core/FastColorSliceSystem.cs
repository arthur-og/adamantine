#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes Terraria.Lighting.GetColor4Slice, GetColor9Slice (Color[] and Vector3[] overloads),
/// and GetCornerColors with 100% bit-exact vanilla parity:
/// - Zero-delegate flat LightMapAccess.TryGetActiveGridFast cache
/// - Hoists Lighting.GlobalBrightness once per slice with gb == 1f specialization
/// - All-zero 3x3 fast-path in FillColor9Slice & FillCornerColors
/// - 3-column streaming in FillCornerColors (peaks at 5 live Vector3s, zero XMM spill)
/// - Branchless Math.Min(v, 255) packing via PackedValue
/// - Public direct entrypoints (GetCornerColorsDirect / GetColor9SliceDirect / GetColor4SliceDirect)
///   for in-place ILHook call sites (zero MonoMod trampoline)
/// - Cleanly falls back for Retro/Trippy/custom modded ILightingEngine
/// </summary>
public sealed class FastColorSliceSystem : ModSystem
{
    private const uint BlackPacked = 0xFF000000u;

    private delegate void SpiritModifyWaterColorsDelegate(int x, int y, ref VertexColors colors, bool partial);
    private delegate bool SpiritOnWaterColorInvoker(int x, int y, ref VertexColors colors, bool partial);
    private static Func<bool>? _getSpiritWaterAlphaIsLiquid;
    private static SpiritModifyWaterColorsDelegate? _spiritWaterAlphaModifyColors;
    private static SpiritOnWaterColorInvoker? _invokeSpiritOnWaterColor;
    private static bool _spiritWaterAlphaInlined;
    internal static bool SpiritWaterAlphaBound => _getSpiritWaterAlphaIsLiquid is not null && (_spiritWaterAlphaInlined || _spiritWaterAlphaModifyColors is not null);

    internal static long Slice4Calls { get; private set; }
    internal static long Slice9Calls { get; private set; }
    internal static long CornerCalls { get; private set; }
    internal static long SliceFallbacks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();
        if (!LightMapAccess.IsReady)
        {
            Mod.Logger.Warn("[Adamantine] Could not bind LightingEngine internals; FastColorSlice disabled.");
            return;
        }

        On_Lighting.GetColor4Slice_int_int_refColorArray += OnGetColor4SliceColor;
        On_Lighting.GetColor4Slice_int_int_refVector3Array += OnGetColor4SliceVector;
        On_Lighting.GetColor9Slice_int_int_refColorArray += OnGetColor9SliceColor;
        On_Lighting.GetColor9Slice_int_int_refVector3Array += OnGetColor9SliceVector;
        On_Lighting.GetCornerColors += OnGetCornerColors;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        _getSpiritWaterAlphaIsLiquid = null;
        _spiritWaterAlphaModifyColors = null;
        _invokeSpiritOnWaterColor = null;
        _spiritWaterAlphaInlined = false;
        try
        {
            if (ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) && spirit.Code is not null)
            {
                Type? waType = spirit.Code.GetType("SpiritReforged.Common.Visuals.WaterAlpha");
                FieldInfo? fIsLiquid = waType?.GetField("IsLiquid", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                FieldInfo? fOnWaterColor = waType?.GetField("OnWaterColor", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo? mModify = waType?.GetMethod(
                    "ModifyColors",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(int), typeof(int), typeof(VertexColors).MakeByRefType(), typeof(bool) },
                    null);
                if (fIsLiquid is not null && fIsLiquid.FieldType == typeof(bool) && mModify is not null)
                {
                    _getSpiritWaterAlphaIsLiquid = System.Linq.Expressions.Expression.Lambda<Func<bool>>(
                        System.Linq.Expressions.Expression.Field(null, fIsLiquid)).Compile();
                    _spiritWaterAlphaModifyColors = (SpiritModifyWaterColorsDelegate)Delegate.CreateDelegate(
                        typeof(SpiritModifyWaterColorsDelegate), mModify);

                    // Compile zero-trampoline WaterAlpha.OnWaterColor invoker so we can inline ModifyColors +
                    // WaterAlphaColorClamp4Fast directly without attaching a MonoMod SyncProxy to ColorClamp.
                    if (fOnWaterColor is not null)
                    {
                        MethodInfo? inv = fOnWaterColor.FieldType.GetMethod("Invoke");
                        if (inv is not null && inv.ReturnType == typeof(bool) && inv.GetParameters().Length == 4)
                        {
                            var pX = System.Linq.Expressions.Expression.Parameter(typeof(int), "x");
                            var pY = System.Linq.Expressions.Expression.Parameter(typeof(int), "y");
                            var pC = System.Linq.Expressions.Expression.Parameter(typeof(VertexColors).MakeByRefType(), "c");
                            var pP = System.Linq.Expressions.Expression.Parameter(typeof(bool), "p");
                            var vDel = System.Linq.Expressions.Expression.Variable(fOnWaterColor.FieldType, "d");
                            var body = System.Linq.Expressions.Expression.Block(
                                new[] { vDel },
                                System.Linq.Expressions.Expression.Assign(vDel, System.Linq.Expressions.Expression.Field(null, fOnWaterColor)),
                                System.Linq.Expressions.Expression.Condition(
                                    System.Linq.Expressions.Expression.Equal(vDel, System.Linq.Expressions.Expression.Constant(null, fOnWaterColor.FieldType)),
                                    System.Linq.Expressions.Expression.Constant(true),
                                    System.Linq.Expressions.Expression.Call(vDel, inv, pX, pY, pC, pP)));
                            _invokeSpiritOnWaterColor = System.Linq.Expressions.Expression.Lambda<SpiritOnWaterColorInvoker>(body, pX, pY, pC, pP).Compile();
                            _spiritWaterAlphaInlined = true;
                        }
                    }

                    Mod.Logger.Info(
                        _spiritWaterAlphaInlined
                            ? "[Adamantine] FastColorSlice: inlined SpiritReforged WaterAlpha.ModifyColors + ColorClamp (zero SyncProxy, ocean sunbeams & MossAmbience preserved)."
                            : "[Adamantine] FastColorSlice: bound SpiritReforged WaterAlpha.ModifyColors (zero-trampoline ocean sunbeams preserved).");
                }
            }
        }
        catch (Exception ex)
        {
            _getSpiritWaterAlphaIsLiquid = null;
            _spiritWaterAlphaModifyColors = null;
            _invokeSpiritOnWaterColor = null;
            _spiritWaterAlphaInlined = false;
            Mod.Logger.Debug($"[Adamantine] SpiritReforged WaterAlpha binding skipped: {ex.Message}");
        }
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        _getSpiritWaterAlphaIsLiquid = null;
        _spiritWaterAlphaModifyColors = null;
        _invokeSpiritOnWaterColor = null;
        _spiritWaterAlphaInlined = false;

        On_Lighting.GetColor4Slice_int_int_refColorArray -= OnGetColor4SliceColor;
        On_Lighting.GetColor4Slice_int_int_refVector3Array -= OnGetColor4SliceVector;
        On_Lighting.GetColor9Slice_int_int_refColorArray -= OnGetColor9SliceColor;
        On_Lighting.GetColor9Slice_int_int_refVector3Array -= OnGetColor9SliceVector;
        On_Lighting.GetCornerColors -= OnGetCornerColors;
    }

    internal static void ResetStats()
    {
        Slice4Calls = 0;
        Slice9Calls = 0;
        CornerCalls = 0;
        SliceFallbacks = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetCornerColorsDirect(int centerX, int centerY, out VertexColors vertices, float scale)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            Lighting.GetCornerColors(centerX, centerY, out vertices, scale);
            return;
        }

        FillCornerColorsFlat(centerX, centerY, out vertices, scale, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        CornerCalls++;
    }

    /// <summary>
    /// Zero-trampoline corner-color path for LiquidRenderer.DrawNormalLiquids.
    /// Preserves SpiritReforged's WaterAlpha.ModifyColors ocean sunbeams/transparency when active.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetCornerColorsForLiquidDirect(int centerX, int centerY, out VertexColors vertices, float scale)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            Lighting.GetCornerColors(centerX, centerY, out vertices, scale);
            return;
        }

        float gb = Lighting.GlobalBrightness;
        FillCornerColorsFlat(centerX, centerY, out vertices, scale, ax, ay, aw, ah, awM2, ahM2, colors, height, gb);
        if (_getSpiritWaterAlphaIsLiquid is not null && _getSpiritWaterAlphaIsLiquid())
        {
            if (_spiritWaterAlphaInlined)
            {
                if (_invokeSpiritOnWaterColor is null || _invokeSpiritOnWaterColor(centerX, centerY, ref vertices, false))
                {
                    float strength = Main.LocalPlayer.ZoneBeach ? 1f : 0.75f;
                    float totalStrength = 0.72f * strength;
                    float waveStrength = 0.35f * strength;
                    FastModCompatSystem.WaterAlphaColorClamp4Fast(
                        ref vertices, centerX, centerY, totalStrength, waveStrength,
                        ax, ay, aw, ah, colors, height, gb);
                }
            }
            else if (_spiritWaterAlphaModifyColors is not null)
            {
                _spiritWaterAlphaModifyColors(centerX, centerY, ref vertices, false);
            }
        }
        CornerCalls++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetColor9SliceDirect(int x, int y, ref Color[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 9 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            Lighting.GetColor9Slice(x, y, ref slices);
            return;
        }

        FillColor9SliceFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice9Calls++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GetColor4SliceDirect(int x, int y, ref Color[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 4 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            Lighting.GetColor4Slice(x, y, ref slices);
            return;
        }

        FillColor4SliceFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice4Calls++;
    }

    private static void OnGetColor4SliceColor(
        On_Lighting.orig_GetColor4Slice_int_int_refColorArray orig,
        int x,
        int y,
        ref Color[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 4 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor4SliceFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice4Calls++;
    }

    private static void OnGetColor4SliceVector(
        On_Lighting.orig_GetColor4Slice_int_int_refVector3Array orig,
        int x,
        int y,
        ref Vector3[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 4 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor4SliceVecFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice4Calls++;
    }

    private static void OnGetColor9SliceColor(
        On_Lighting.orig_GetColor9Slice_int_int_refColorArray orig,
        int x,
        int y,
        ref Color[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 9 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor9SliceFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice9Calls++;
    }

    private static void OnGetColor9SliceVector(
        On_Lighting.orig_GetColor9Slice_int_int_refVector3Array orig,
        int x,
        int y,
        ref Vector3[] slices)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            slices is null || slices.Length < 9 ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor9SliceVecFlat(x, y, slices, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        Slice9Calls++;
    }

    private static void OnGetCornerColors(
        On_Lighting.orig_GetCornerColors orig,
        int centerX,
        int centerY,
        out VertexColors vertices,
        float scale)
    {
        if (!AdamantineConfig.FastColorSliceEnabled ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out int awM2, out int ahM2,
                out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(centerX, centerY, out vertices, scale);
            return;
        }

        FillCornerColorsFlat(centerX, centerY, out vertices, scale, ax, ay, aw, ah, awM2, ahM2, colors, height, Lighting.GlobalBrightness);
        CornerCalls++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillCornerColors(
        int centerX,
        int centerY,
        out VertexColors vertices,
        float scale,
        Rectangle area,
        Vector3[] colors,
        int mapHeight,
        float gb) =>
        FillCornerColorsFlat(centerX, centerY, out vertices, scale, area.X, area.Y, area.Width, area.Height, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2), colors, mapHeight, gb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillCornerColorsFlat(
        int centerX,
        int centerY,
        out VertexColors vertices,
        float scale,
        int ax,
        int ay,
        int aw,
        int ah,
        int awM2,
        int ahM2,
        Vector3[] colors,
        int mapHeight,
        float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = centerX - ax;
        int ly = centerY - ay;
        // Exact vanilla Lighting.GetCornerColors IL order: gb * scale * 63.75f, raw packed OR.
        float s = gb * scale * 63.75f;

        // Stream 3 columns (center -> left -> right): peaks at 5 live Vector3s to prevent XMM spills.
        if ((uint)(lx - 1) < (uint)awM2 && (uint)(ly - 1) < (uint)ahM2)
        {
            int col = lx * mapHeight + ly;
            Vector3 up = Unsafe.Add(ref cBase, col - 1);
            Vector3 c = Unsafe.Add(ref cBase, col);
            Vector3 down = Unsafe.Add(ref cBase, col + 1);

            int colL = col - mapHeight;
            Vector3 tl = Unsafe.Add(ref cBase, colL - 1);
            Vector3 left = Unsafe.Add(ref cBase, colL);
            Vector3 bl = Unsafe.Add(ref cBase, colL + 1);
            vertices.TopLeftColor = PackCorner(up, tl, left, c, s);
            vertices.BottomLeftColor = PackCorner(down, bl, left, c, s);

            int colR = col + mapHeight;
            Vector3 tr = Unsafe.Add(ref cBase, colR - 1);
            Vector3 right = Unsafe.Add(ref cBase, colR);
            Vector3 br = Unsafe.Add(ref cBase, colR + 1);
            vertices.TopRightColor = PackCorner(up, tr, right, c, s);
            vertices.BottomRightColor = PackCorner(down, br, right, c, s);
            return;
        }

        Vector3 upB = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1);
        Vector3 cB = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly);
        Vector3 downB = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1);

        Vector3 tlB = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly - 1);
        Vector3 leftB = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly);
        Vector3 blB = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly + 1);
        vertices.TopLeftColor = PackCorner(upB, tlB, leftB, cB, s);
        vertices.BottomLeftColor = PackCorner(downB, blB, leftB, cB, s);

        Vector3 trB = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly - 1);
        Vector3 rightB = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly);
        Vector3 brB = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly + 1);
        vertices.TopRightColor = PackCorner(upB, trB, rightB, cB, s);
        vertices.BottomRightColor = PackCorner(downB, brB, rightB, cB, s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackCorner(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float s)
    {
        float rx = a.X + b.X + c.X + d.X;
        float ry = a.Y + b.Y + c.Y + d.Y;
        float rz = a.Z + b.Z + c.Z + d.Z;
        if (rx == 0f && ry == 0f && rz == 0f)
            return new Color { PackedValue = BlackPacked };

        int r = Math.Min((int)(rx * s), 255);
        int g = Math.Min((int)(ry * s), 255);
        int bl = Math.Min((int)(rz * s), 255);
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (bl << 16) | -16777216)),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4Slice(
        int x, int y, Color[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb) =>
        FillColor4SliceFlat(x, y, slices, area.X, area.Y, area.Width, area.Height, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2), colors, mapHeight, gb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4SliceFlat(
        int x, int y, Color[] slices, int ax, int ay, int aw, int ah, int awM2, int ahM2, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = x - ax;
        int ly = y - ay;
        Vector3 up, down, left, right;

        if ((uint)(lx - 1) < (uint)awM2 && (uint)(ly - 1) < (uint)ahM2)
        {
            int center = lx * mapHeight + ly;
            up = Unsafe.Add(ref cBase, center - 1);
            down = Unsafe.Add(ref cBase, center + 1);
            left = Unsafe.Add(ref cBase, center - mapHeight);
            right = Unsafe.Add(ref cBase, center + mapHeight);
        }
        else
        {
            up = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1);
            down = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1);
            left = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly);
            right = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly);
        }

        float upSum = up.X + up.Y + up.Z;
        float downSum = down.X + down.Y + down.Z;
        float rightSum = right.X + right.Y + right.Z;
        float leftSum = left.X + left.Y + left.Z;

        // Preserve vanilla blt.un NaN semantics exactly: !(vertSum < sideSum) takes side, else vertical.
        ref Color dst = ref MemoryMarshal.GetArrayDataReference(slices);
        if (gb == 1f)
        {
            Unsafe.Add(ref dst, 0) = PackColorUnit(!(upSum < leftSum) ? left : up);
            Unsafe.Add(ref dst, 1) = PackColorUnit(!(upSum < rightSum) ? right : up);
            Unsafe.Add(ref dst, 2) = PackColorUnit(!(downSum < leftSum) ? left : down);
            Unsafe.Add(ref dst, 3) = PackColorUnit(!(downSum < rightSum) ? right : down);
        }
        else
        {
            Unsafe.Add(ref dst, 0) = PackColor(!(upSum < leftSum) ? left : up, gb);
            Unsafe.Add(ref dst, 1) = PackColor(!(upSum < rightSum) ? right : up, gb);
            Unsafe.Add(ref dst, 2) = PackColor(!(downSum < leftSum) ? left : down, gb);
            Unsafe.Add(ref dst, 3) = PackColor(!(downSum < rightSum) ? right : down, gb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4Slice(
        int x, int y, Vector3[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb) =>
        FillColor4SliceVecFlat(x, y, slices, area.X, area.Y, area.Width, area.Height, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2), colors, mapHeight, gb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4SliceVecFlat(
        int x, int y, Vector3[] slices, int ax, int ay, int aw, int ah, int awM2, int ahM2, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = x - ax;
        int ly = y - ay;
        Vector3 up, down, left, right;

        if ((uint)(lx - 1) < (uint)awM2 && (uint)(ly - 1) < (uint)ahM2)
        {
            int center = lx * mapHeight + ly;
            up = Unsafe.Add(ref cBase, center - 1);
            down = Unsafe.Add(ref cBase, center + 1);
            left = Unsafe.Add(ref cBase, center - mapHeight);
            right = Unsafe.Add(ref cBase, center + mapHeight);
        }
        else
        {
            up = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1);
            down = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1);
            left = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly);
            right = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly);
        }

        float upSum = up.X + up.Y + up.Z;
        float downSum = down.X + down.Y + down.Z;
        float rightSum = right.X + right.Y + right.Z;
        float leftSum = left.X + left.Y + left.Z;

        ref Vector3 dst = ref MemoryMarshal.GetArrayDataReference(slices);
        if (gb == 1f)
        {
            Unsafe.Add(ref dst, 0) = !(upSum < leftSum) ? left : up;
            Unsafe.Add(ref dst, 1) = !(upSum < rightSum) ? right : up;
            Unsafe.Add(ref dst, 2) = !(downSum < leftSum) ? left : down;
            Unsafe.Add(ref dst, 3) = !(downSum < rightSum) ? right : down;
        }
        else
        {
            Unsafe.Add(ref dst, 0) = (!(upSum < leftSum) ? left : up) * gb;
            Unsafe.Add(ref dst, 1) = (!(upSum < rightSum) ? right : up) * gb;
            Unsafe.Add(ref dst, 2) = (!(downSum < leftSum) ? left : down) * gb;
            Unsafe.Add(ref dst, 3) = (!(downSum < rightSum) ? right : down) * gb;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9Slice(
        int x, int y, Color[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb) =>
        FillColor9SliceFlat(x, y, slices, area.X, area.Y, area.Width, area.Height, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2), colors, mapHeight, gb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9SliceFlat(
        int x, int y, Color[] slices, int ax, int ay, int aw, int ah, int awM2, int ahM2, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Color dst = ref MemoryMarshal.GetArrayDataReference(slices);
        int lx = x - ax;
        int ly = y - ay;

        if ((uint)(lx - 1) < (uint)awM2 && (uint)(ly - 1) < (uint)ahM2)
        {
            int col = lx * mapHeight + ly;
            int colL = col - mapHeight;
            int colR = col + mapHeight;

            Vector3 c0 = Unsafe.Add(ref cBase, colL - 1);
            Vector3 c3 = Unsafe.Add(ref cBase, colL);
            Vector3 c6 = Unsafe.Add(ref cBase, colL + 1);
            Vector3 c1 = Unsafe.Add(ref cBase, col - 1);
            Vector3 c4 = Unsafe.Add(ref cBase, col);
            Vector3 c7 = Unsafe.Add(ref cBase, col + 1);
            Vector3 c2 = Unsafe.Add(ref cBase, colR - 1);
            Vector3 c5 = Unsafe.Add(ref cBase, colR);
            Vector3 c8 = Unsafe.Add(ref cBase, colR + 1);

            if (IsAllZero9(c0, c1, c2, c3, c4, c5, c6, c7, c8))
            {
                FillBlack9(ref dst);
                return;
            }

            if (gb == 1f)
            {
                Unsafe.Add(ref dst, 0) = PackColor9Unit(c0);
                Unsafe.Add(ref dst, 1) = PackColor9Unit(c1);
                Unsafe.Add(ref dst, 2) = PackColor9Unit(c2);
                Unsafe.Add(ref dst, 3) = PackColor9Unit(c3);
                Unsafe.Add(ref dst, 4) = PackColor9Unit(c4);
                Unsafe.Add(ref dst, 5) = PackColor9Unit(c5);
                Unsafe.Add(ref dst, 6) = PackColor9Unit(c6);
                Unsafe.Add(ref dst, 7) = PackColor9Unit(c7);
                Unsafe.Add(ref dst, 8) = PackColor9Unit(c8);
            }
            else
            {
                Unsafe.Add(ref dst, 0) = PackColor9(c0, gb);
                Unsafe.Add(ref dst, 1) = PackColor9(c1, gb);
                Unsafe.Add(ref dst, 2) = PackColor9(c2, gb);
                Unsafe.Add(ref dst, 3) = PackColor9(c3, gb);
                Unsafe.Add(ref dst, 4) = PackColor9(c4, gb);
                Unsafe.Add(ref dst, 5) = PackColor9(c5, gb);
                Unsafe.Add(ref dst, 6) = PackColor9(c6, gb);
                Unsafe.Add(ref dst, 7) = PackColor9(c7, gb);
                Unsafe.Add(ref dst, 8) = PackColor9(c8, gb);
            }
            return;
        }

        if (gb == 1f)
        {
            Unsafe.Add(ref dst, 0) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly - 1));
            Unsafe.Add(ref dst, 3) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly));
            Unsafe.Add(ref dst, 6) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly + 1));

            Unsafe.Add(ref dst, 1) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1));
            Unsafe.Add(ref dst, 4) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly));
            Unsafe.Add(ref dst, 7) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1));

            Unsafe.Add(ref dst, 2) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly - 1));
            Unsafe.Add(ref dst, 5) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly));
            Unsafe.Add(ref dst, 8) = PackColor9Unit(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly + 1));
        }
        else
        {
            Unsafe.Add(ref dst, 0) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly - 1), gb);
            Unsafe.Add(ref dst, 3) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly), gb);
            Unsafe.Add(ref dst, 6) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly + 1), gb);

            Unsafe.Add(ref dst, 1) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1), gb);
            Unsafe.Add(ref dst, 4) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly), gb);
            Unsafe.Add(ref dst, 7) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1), gb);

            Unsafe.Add(ref dst, 2) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly - 1), gb);
            Unsafe.Add(ref dst, 5) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly), gb);
            Unsafe.Add(ref dst, 8) = PackColor9(ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly + 1), gb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9Slice(
        int x, int y, Vector3[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb) =>
        FillColor9SliceVecFlat(x, y, slices, area.X, area.Y, area.Width, area.Height, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2), colors, mapHeight, gb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9SliceVecFlat(
        int x, int y, Vector3[] slices, int ax, int ay, int aw, int ah, int awM2, int ahM2, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 dst = ref MemoryMarshal.GetArrayDataReference(slices);
        int lx = x - ax;
        int ly = y - ay;

        if ((uint)(lx - 1) < (uint)awM2 && (uint)(ly - 1) < (uint)ahM2)
        {
            int col = lx * mapHeight + ly;
            int colL = col - mapHeight;
            int colR = col + mapHeight;

            if (gb == 1f)
            {
                Unsafe.Add(ref dst, 0) = Unsafe.Add(ref cBase, colL - 1);
                Unsafe.Add(ref dst, 3) = Unsafe.Add(ref cBase, colL);
                Unsafe.Add(ref dst, 6) = Unsafe.Add(ref cBase, colL + 1);
                Unsafe.Add(ref dst, 1) = Unsafe.Add(ref cBase, col - 1);
                Unsafe.Add(ref dst, 4) = Unsafe.Add(ref cBase, col);
                Unsafe.Add(ref dst, 7) = Unsafe.Add(ref cBase, col + 1);
                Unsafe.Add(ref dst, 2) = Unsafe.Add(ref cBase, colR - 1);
                Unsafe.Add(ref dst, 5) = Unsafe.Add(ref cBase, colR);
                Unsafe.Add(ref dst, 8) = Unsafe.Add(ref cBase, colR + 1);
            }
            else
            {
                Unsafe.Add(ref dst, 0) = Unsafe.Add(ref cBase, colL - 1) * gb;
                Unsafe.Add(ref dst, 3) = Unsafe.Add(ref cBase, colL) * gb;
                Unsafe.Add(ref dst, 6) = Unsafe.Add(ref cBase, colL + 1) * gb;
                Unsafe.Add(ref dst, 1) = Unsafe.Add(ref cBase, col - 1) * gb;
                Unsafe.Add(ref dst, 4) = Unsafe.Add(ref cBase, col) * gb;
                Unsafe.Add(ref dst, 7) = Unsafe.Add(ref cBase, col + 1) * gb;
                Unsafe.Add(ref dst, 2) = Unsafe.Add(ref cBase, colR - 1) * gb;
                Unsafe.Add(ref dst, 5) = Unsafe.Add(ref cBase, colR) * gb;
                Unsafe.Add(ref dst, 8) = Unsafe.Add(ref cBase, colR + 1) * gb;
            }
            return;
        }

        if (gb == 1f)
        {
            Unsafe.Add(ref dst, 0) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly - 1);
            Unsafe.Add(ref dst, 3) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly);
            Unsafe.Add(ref dst, 6) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly + 1);
            Unsafe.Add(ref dst, 1) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1);
            Unsafe.Add(ref dst, 4) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly);
            Unsafe.Add(ref dst, 7) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1);
            Unsafe.Add(ref dst, 2) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly - 1);
            Unsafe.Add(ref dst, 5) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly);
            Unsafe.Add(ref dst, 8) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly + 1);
        }
        else
        {
            Unsafe.Add(ref dst, 0) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly - 1) * gb;
            Unsafe.Add(ref dst, 3) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly) * gb;
            Unsafe.Add(ref dst, 6) = ReadBounded(ref cBase, aw, ah, mapHeight, lx - 1, ly + 1) * gb;
            Unsafe.Add(ref dst, 1) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly - 1) * gb;
            Unsafe.Add(ref dst, 4) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly) * gb;
            Unsafe.Add(ref dst, 7) = ReadBounded(ref cBase, aw, ah, mapHeight, lx, ly + 1) * gb;
            Unsafe.Add(ref dst, 2) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly - 1) * gb;
            Unsafe.Add(ref dst, 5) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly) * gb;
            Unsafe.Add(ref dst, 8) = ReadBounded(ref cBase, aw, ah, mapHeight, lx + 1, ly + 1) * gb;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllZero9(
        Vector3 c0, Vector3 c1, Vector3 c2,
        Vector3 c3, Vector3 c4, Vector3 c5,
        Vector3 c6, Vector3 c7, Vector3 c8)
    {
        return (c0.X == 0f && c0.Y == 0f && c0.Z == 0f) &&
               (c1.X == 0f && c1.Y == 0f && c1.Z == 0f) &&
               (c2.X == 0f && c2.Y == 0f && c2.Z == 0f) &&
               (c3.X == 0f && c3.Y == 0f && c3.Z == 0f) &&
               (c4.X == 0f && c4.Y == 0f && c4.Z == 0f) &&
               (c5.X == 0f && c5.Y == 0f && c5.Z == 0f) &&
               (c6.X == 0f && c6.Y == 0f && c6.Z == 0f) &&
               (c7.X == 0f && c7.Y == 0f && c7.Z == 0f) &&
               (c8.X == 0f && c8.Y == 0f && c8.Z == 0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillBlack9(ref Color dst)
    {
        Color black = new Color { PackedValue = BlackPacked };
        Unsafe.Add(ref dst, 0) = black;
        Unsafe.Add(ref dst, 1) = black;
        Unsafe.Add(ref dst, 2) = black;
        Unsafe.Add(ref dst, 3) = black;
        Unsafe.Add(ref dst, 4) = black;
        Unsafe.Add(ref dst, 5) = black;
        Unsafe.Add(ref dst, 6) = black;
        Unsafe.Add(ref dst, 7) = black;
        Unsafe.Add(ref dst, 8) = black;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 ReadBounded(ref Vector3 cBase, int w, int h, int mapHeight, int lx, int ly)
    {
        if ((uint)lx >= (uint)w || (uint)ly >= (uint)h)
            return Vector3.Zero;
        return Unsafe.Add(ref cBase, lx * mapHeight + ly);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackColor(Vector3 c, float gb)
    {
        // Matches vanilla GetColor4Slice IL order: (int)(255f * c.X * gb), clamp > 255, byte cast.
        int r = Math.Min((int)(255f * c.X * gb), 255);
        int g = Math.Min((int)(255f * c.Y * gb), 255);
        int b = Math.Min((int)(255f * c.Z * gb), 255);
        return new Color
        {
            PackedValue = (uint)(byte)r | ((uint)(byte)g << 8) | ((uint)(byte)b << 16) | BlackPacked,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackColorUnit(Vector3 c)
    {
        int r = Math.Min((int)(255f * c.X), 255);
        int g = Math.Min((int)(255f * c.Y), 255);
        int b = Math.Min((int)(255f * c.Z), 255);
        return new Color
        {
            PackedValue = (uint)(byte)r | ((uint)(byte)g << 8) | ((uint)(byte)b << 16) | BlackPacked,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackColor9(Vector3 c, float gb)
    {
        // Matches vanilla GetColor9Slice IL bit-for-bit: raw (r | (g << 8) | (b << 16) | -16777216).
        int r = Math.Min((int)(255f * c.X * gb), 255);
        int g = Math.Min((int)(255f * c.Y * gb), 255);
        int b = Math.Min((int)(255f * c.Z * gb), 255);
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (b << 16) | -16777216)),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackColor9Unit(Vector3 c)
    {
        int r = Math.Min((int)(255f * c.X), 255);
        int g = Math.Min((int)(255f * c.Y), 255);
        int b = Math.Min((int)(255f * c.Z), 255);
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (b << 16) | -16777216)),
        };
    }
}

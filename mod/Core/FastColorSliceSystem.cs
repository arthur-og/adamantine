#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes Terraria.Lighting.GetColor4Slice and GetColor9Slice (both Color[] and Vector3[] overloads)
/// with 100% bit-exact vanilla parity (inspired by Not Quite Nitrate's BetterGetColorSlice):
/// - Direct column-major LightMap._colors reads (zero ILightingEngine virtual dispatch, zero Rectangle.Contains)
/// - Hoists Lighting.GlobalBrightness once per slice instead of 4/9/12/27 redundant calls
/// - Packs XNA Color directly via PackedValue instead of 4-arg Color constructor calls
/// - Cleanly falls back to orig(...) for Retro/Trippy/custom modded ILightingEngine
/// </summary>
public sealed class FastColorSliceSystem : ModSystem
{
    internal static long Slice4Calls { get; private set; }
    internal static long Slice9Calls { get; private set; }
    internal static long CornerCalls { get; private set; }
    internal static long SliceFallbacks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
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

    public override void Unload()
    {
        if (Main.dedServ)
            return;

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

    private static void OnGetColor4SliceColor(
        On_Lighting.orig_GetColor4Slice_int_int_refColorArray orig,
        int x,
        int y,
        ref Color[] slices)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastColorSlice) ||
            slices is null || slices.Length < 4 ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor4Slice(x, y, slices, area, colors, height, Lighting.GlobalBrightness);
        Slice4Calls++;
    }

    private static void OnGetColor4SliceVector(
        On_Lighting.orig_GetColor4Slice_int_int_refVector3Array orig,
        int x,
        int y,
        ref Vector3[] slices)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastColorSlice) ||
            slices is null || slices.Length < 4 ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor4Slice(x, y, slices, area, colors, height, Lighting.GlobalBrightness);
        Slice4Calls++;
    }

    private static void OnGetColor9SliceColor(
        On_Lighting.orig_GetColor9Slice_int_int_refColorArray orig,
        int x,
        int y,
        ref Color[] slices)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastColorSlice) ||
            slices is null || slices.Length < 9 ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor9Slice(x, y, slices, area, colors, height, Lighting.GlobalBrightness);
        Slice9Calls++;
    }

    private static void OnGetColor9SliceVector(
        On_Lighting.orig_GetColor9Slice_int_int_refVector3Array orig,
        int x,
        int y,
        ref Vector3[] slices)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastColorSlice) ||
            slices is null || slices.Length < 9 ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(x, y, ref slices);
            return;
        }

        FillColor9Slice(x, y, slices, area, colors, height, Lighting.GlobalBrightness);
        Slice9Calls++;
    }

    private static void OnGetCornerColors(
        On_Lighting.orig_GetCornerColors orig,
        int centerX,
        int centerY,
        out VertexColors vertices,
        float scale)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastColorSlice) ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height))
        {
            SliceFallbacks++;
            orig(centerX, centerY, out vertices, scale);
            return;
        }

        FillCornerColors(centerX, centerY, out vertices, scale, area, colors, height, Lighting.GlobalBrightness);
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
        float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = centerX - area.X;
        int ly = centerY - area.Y;
        Vector3 c, up, down, left, right, tl, tr, bl, br;

        if ((uint)(lx - 1) < (uint)(area.Width - 2) && (uint)(ly - 1) < (uint)(area.Height - 2))
        {
            int col = lx * mapHeight + ly;
            int colL = col - mapHeight;
            int colR = col + mapHeight;
            tl = Unsafe.Add(ref cBase, colL - 1);
            left = Unsafe.Add(ref cBase, colL);
            bl = Unsafe.Add(ref cBase, colL + 1);
            up = Unsafe.Add(ref cBase, col - 1);
            c = Unsafe.Add(ref cBase, col);
            down = Unsafe.Add(ref cBase, col + 1);
            tr = Unsafe.Add(ref cBase, colR - 1);
            right = Unsafe.Add(ref cBase, colR);
            br = Unsafe.Add(ref cBase, colR + 1);
        }
        else
        {
            int w = area.Width;
            int h = area.Height;
            c = ReadBounded(ref cBase, w, h, mapHeight, lx, ly);
            up = ReadBounded(ref cBase, w, h, mapHeight, lx, ly - 1);
            down = ReadBounded(ref cBase, w, h, mapHeight, lx, ly + 1);
            left = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly);
            right = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly);
            tl = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly - 1);
            tr = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly - 1);
            bl = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly + 1);
            br = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly + 1);
        }

        // Exact vanilla Lighting.GetCornerColors IL order: gb * scale * 63.75f, raw packed OR.
        float s = gb * scale * 63.75f;
        vertices.TopLeftColor = PackCorner(up, tl, left, c, s);
        vertices.TopRightColor = PackCorner(up, tr, right, c, s);
        vertices.BottomLeftColor = PackCorner(down, bl, left, c, s);
        vertices.BottomRightColor = PackCorner(down, br, right, c, s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackCorner(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float s)
    {
        int r = (int)((a.X + b.X + c.X + d.X) * s);
        int g = (int)((a.Y + b.Y + c.Y + d.Y) * s);
        int bl = (int)((a.Z + b.Z + c.Z + d.Z) * s);
        if (r > 255) r = 255;
        if (g > 255) g = 255;
        if (bl > 255) bl = 255;
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (bl << 16) | -16777216)),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4Slice(
        int x, int y, Color[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = x - area.X;
        int ly = y - area.Y;
        Vector3 up, down, left, right;

        if ((uint)(lx - 1) < (uint)(area.Width - 2) && (uint)(ly - 1) < (uint)(area.Height - 2))
        {
            int center = lx * mapHeight + ly;
            up = Unsafe.Add(ref cBase, center - 1);
            down = Unsafe.Add(ref cBase, center + 1);
            left = Unsafe.Add(ref cBase, center - mapHeight);
            right = Unsafe.Add(ref cBase, center + mapHeight);
        }
        else
        {
            up = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx, ly - 1);
            down = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx, ly + 1);
            left = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx - 1, ly);
            right = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx + 1, ly);
        }

        float upSum = up.X + up.Y + up.Z;
        float downSum = down.X + down.Y + down.Z;
        float rightSum = right.X + right.Y + right.Z;
        float leftSum = left.X + left.Y + left.Z;

        // Preserve vanilla blt.un NaN semantics exactly: !(vertSum < sideSum) takes side, else vertical.
        ref Color dst = ref MemoryMarshal.GetArrayDataReference(slices);
        Unsafe.Add(ref dst, 0) = PackColor(!(upSum < leftSum) ? left : up, gb);
        Unsafe.Add(ref dst, 1) = PackColor(!(upSum < rightSum) ? right : up, gb);
        Unsafe.Add(ref dst, 2) = PackColor(!(downSum < leftSum) ? left : down, gb);
        Unsafe.Add(ref dst, 3) = PackColor(!(downSum < rightSum) ? right : down, gb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor4Slice(
        int x, int y, Vector3[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        int lx = x - area.X;
        int ly = y - area.Y;
        Vector3 up, down, left, right;

        if ((uint)(lx - 1) < (uint)(area.Width - 2) && (uint)(ly - 1) < (uint)(area.Height - 2))
        {
            int center = lx * mapHeight + ly;
            up = Unsafe.Add(ref cBase, center - 1);
            down = Unsafe.Add(ref cBase, center + 1);
            left = Unsafe.Add(ref cBase, center - mapHeight);
            right = Unsafe.Add(ref cBase, center + mapHeight);
        }
        else
        {
            up = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx, ly - 1);
            down = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx, ly + 1);
            left = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx - 1, ly);
            right = ReadBounded(ref cBase, area.Width, area.Height, mapHeight, lx + 1, ly);
        }

        float upSum = up.X + up.Y + up.Z;
        float downSum = down.X + down.Y + down.Z;
        float rightSum = right.X + right.Y + right.Z;
        float leftSum = left.X + left.Y + left.Z;

        ref Vector3 dst = ref MemoryMarshal.GetArrayDataReference(slices);
        Unsafe.Add(ref dst, 0) = (!(upSum < leftSum) ? left : up) * gb;
        Unsafe.Add(ref dst, 1) = (!(upSum < rightSum) ? right : up) * gb;
        Unsafe.Add(ref dst, 2) = (!(downSum < leftSum) ? left : down) * gb;
        Unsafe.Add(ref dst, 3) = (!(downSum < rightSum) ? right : down) * gb;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9Slice(
        int x, int y, Color[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Color dst = ref MemoryMarshal.GetArrayDataReference(slices);
        int lx = x - area.X;
        int ly = y - area.Y;

        if ((uint)(lx - 1) < (uint)(area.Width - 2) && (uint)(ly - 1) < (uint)(area.Height - 2))
        {
            int col = lx * mapHeight + ly;
            int colL = col - mapHeight;
            int colR = col + mapHeight;

            Unsafe.Add(ref dst, 0) = PackColor9(Unsafe.Add(ref cBase, colL - 1), gb);
            Unsafe.Add(ref dst, 3) = PackColor9(Unsafe.Add(ref cBase, colL), gb);
            Unsafe.Add(ref dst, 6) = PackColor9(Unsafe.Add(ref cBase, colL + 1), gb);

            Unsafe.Add(ref dst, 1) = PackColor9(Unsafe.Add(ref cBase, col - 1), gb);
            Unsafe.Add(ref dst, 4) = PackColor9(Unsafe.Add(ref cBase, col), gb);
            Unsafe.Add(ref dst, 7) = PackColor9(Unsafe.Add(ref cBase, col + 1), gb);

            Unsafe.Add(ref dst, 2) = PackColor9(Unsafe.Add(ref cBase, colR - 1), gb);
            Unsafe.Add(ref dst, 5) = PackColor9(Unsafe.Add(ref cBase, colR), gb);
            Unsafe.Add(ref dst, 8) = PackColor9(Unsafe.Add(ref cBase, colR + 1), gb);
            return;
        }

        int w = area.Width;
        int h = area.Height;
        Unsafe.Add(ref dst, 0) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly - 1), gb);
        Unsafe.Add(ref dst, 3) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly), gb);
        Unsafe.Add(ref dst, 6) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly + 1), gb);

        Unsafe.Add(ref dst, 1) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx, ly - 1), gb);
        Unsafe.Add(ref dst, 4) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx, ly), gb);
        Unsafe.Add(ref dst, 7) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx, ly + 1), gb);

        Unsafe.Add(ref dst, 2) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly - 1), gb);
        Unsafe.Add(ref dst, 5) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly), gb);
        Unsafe.Add(ref dst, 8) = PackColor9(ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly + 1), gb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillColor9Slice(
        int x, int y, Vector3[] slices, Rectangle area, Vector3[] colors, int mapHeight, float gb)
    {
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        ref Vector3 dst = ref MemoryMarshal.GetArrayDataReference(slices);
        int lx = x - area.X;
        int ly = y - area.Y;

        if ((uint)(lx - 1) < (uint)(area.Width - 2) && (uint)(ly - 1) < (uint)(area.Height - 2))
        {
            int col = lx * mapHeight + ly;
            int colL = col - mapHeight;
            int colR = col + mapHeight;

            Unsafe.Add(ref dst, 0) = Unsafe.Add(ref cBase, colL - 1) * gb;
            Unsafe.Add(ref dst, 3) = Unsafe.Add(ref cBase, colL) * gb;
            Unsafe.Add(ref dst, 6) = Unsafe.Add(ref cBase, colL + 1) * gb;

            Unsafe.Add(ref dst, 1) = Unsafe.Add(ref cBase, col - 1) * gb;
            Unsafe.Add(ref dst, 4) = Unsafe.Add(ref cBase, col) * gb;
            Unsafe.Add(ref dst, 7) = Unsafe.Add(ref cBase, col + 1) * gb;

            Unsafe.Add(ref dst, 2) = Unsafe.Add(ref cBase, colR - 1) * gb;
            Unsafe.Add(ref dst, 5) = Unsafe.Add(ref cBase, colR) * gb;
            Unsafe.Add(ref dst, 8) = Unsafe.Add(ref cBase, colR + 1) * gb;
            return;
        }

        int w = area.Width;
        int h = area.Height;
        Unsafe.Add(ref dst, 0) = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly - 1) * gb;
        Unsafe.Add(ref dst, 3) = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly) * gb;
        Unsafe.Add(ref dst, 6) = ReadBounded(ref cBase, w, h, mapHeight, lx - 1, ly + 1) * gb;

        Unsafe.Add(ref dst, 1) = ReadBounded(ref cBase, w, h, mapHeight, lx, ly - 1) * gb;
        Unsafe.Add(ref dst, 4) = ReadBounded(ref cBase, w, h, mapHeight, lx, ly) * gb;
        Unsafe.Add(ref dst, 7) = ReadBounded(ref cBase, w, h, mapHeight, lx, ly + 1) * gb;

        Unsafe.Add(ref dst, 2) = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly - 1) * gb;
        Unsafe.Add(ref dst, 5) = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly) * gb;
        Unsafe.Add(ref dst, 8) = ReadBounded(ref cBase, w, h, mapHeight, lx + 1, ly + 1) * gb;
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
        int r = (int)(255f * c.X * gb);
        int g = (int)(255f * c.Y * gb);
        int b = (int)(255f * c.Z * gb);
        if (r > 255) r = 255;
        if (g > 255) g = 255;
        if (b > 255) b = 255;
        return new Color
        {
            PackedValue = (uint)(byte)r | ((uint)(byte)g << 8) | ((uint)(byte)b << 16) | 0xFF000000u,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Color PackColor9(Vector3 c, float gb)
    {
        // Matches vanilla GetColor9Slice IL bit-for-bit: raw (r | (g << 8) | (b << 16) | -16777216).
        int r = (int)(255f * c.X * gb);
        int g = (int)(255f * c.Y * gb);
        int b = (int)(255f * c.Z * gb);
        if (r > 255) r = 255;
        if (g > 255) g = 255;
        if (b > 255) b = 255;
        return new Color
        {
            PackedValue = unchecked((uint)(r | (g << 8) | (b << 16) | -16777216)),
        };
    }
}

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
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes Terraria.Main.DrawBlack, Main.RenderBlack, and Main.RenderWalls with exact vanilla parity:
/// - Main.RenderBlack / RenderWalls: reuses static DepthStencilState.Default instead of allocating a
///   native GPU DepthStencilState resource every frame.
/// - Main.DrawBlack: single-threaded column-major scan on P-core (eliminates FastParallel.For E-core
///   stalls and makes both LightMap._colors and Main.tile contiguous sequential reads), checks
///   brightness FIRST using exact integer quantization (zero Math.Floor / division per tile),
///   defers liquidRenderer.HasFullWater to only dark borderline/water tiles, and inlines SolidTile.
/// </summary>
public sealed class FastRenderBlackSystem : ModSystem
{
    internal readonly struct BlackSpan
    {
        public readonly int StartX;
        public readonly int Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public BlackSpan(int startX, int length)
        {
            StartX = startX;
            Length = length;
        }
    }

    private const float WaterBrightnessThreshold = 0.019607844f;

    private static readonly int WaterGeQ = FindMinQuantizedAtLeast(WaterBrightnessThreshold);
    private static readonly int WaterGtQ = FindMinQuantizedGreater(WaterBrightnessThreshold);
    private static readonly int UnderworldLimitQ = FindMaxQuantizedUnder(0.2f);

    private static readonly MethodInfo? GetRenderBlackDssMethod =
        typeof(FastRenderBlackSystem).GetMethod(nameof(GetRenderBlackDepthStencilState), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetRenderWallsDssMethod =
        typeof(FastRenderBlackSystem).GetMethod(nameof(GetRenderWallsDepthStencilState), BindingFlags.Static | BindingFlags.Public);

    private static ModBiome? _sunkenSeaBiome;
    private static bool _sunkenSeaMissing;
    private static DepthStencilState? _vanillaDepthStencilState;
    private static BlackSpan[] _spans = Array.Empty<BlackSpan>();
    private static int[] _rowSpanCounts = Array.Empty<int>();
    private static int[] _runStart = Array.Empty<int>();

    internal static bool RenderBlackIlPatched { get; private set; }
    internal static bool RenderWallsIlPatched { get; private set; }
    internal static long DrawBlackFrames { get; private set; }
    internal static long DrawBlackParallelFrames { get; private set; }
    internal static long DrawBlackSpans { get; private set; }
    internal static long RenderWallsFrames { get; private set; }
    internal static double LastDrawBlackMs { get; private set; }
    internal static double AvgDrawBlackMs { get; private set; }
    internal static double PeakDrawBlackMs { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        RenderBlackIlPatched = false;
        RenderWallsIlPatched = false;
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();

        IL_Main.RenderBlack += PatchRenderBlackDepthStencil;
        IL_Main.RenderWalls += PatchRenderWallsDepthStencil;
        On_Main.DrawBlack += OnDrawBlack;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        _sunkenSeaBiome = null;
        _sunkenSeaMissing = false;
        if (ModLoader.TryGetMod("CalamityMod", out Mod calamity))
        {
            if (calamity.TryFind("SunkenSeaBiome", out ModBiome sunken))
            {
                _sunkenSeaBiome = sunken;
            }
            else
            {
                _sunkenSeaMissing = true;
                Mod.Logger.Warn("[Adamantine] CalamityMod detected but SunkenSeaBiome not found; DrawBlack fast path disabled for safety.");
            }
        }
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        if (_spans.Length > 8192)
            _spans = Array.Empty<BlackSpan>();
        if (_rowSpanCounts.Length > 512)
            _rowSpanCounts = Array.Empty<int>();
        if (_runStart.Length > 512)
            _runStart = Array.Empty<int>();
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        IL_Main.RenderBlack -= PatchRenderBlackDepthStencil;
        IL_Main.RenderWalls -= PatchRenderWallsDepthStencil;
        On_Main.DrawBlack -= OnDrawBlack;
        RenderBlackIlPatched = false;
        RenderWallsIlPatched = false;
        _sunkenSeaBiome = null;
        _sunkenSeaMissing = false;
        _spans = Array.Empty<BlackSpan>();
        _rowSpanCounts = Array.Empty<int>();
        _runStart = Array.Empty<int>();
        DepthStencilState? dss = _vanillaDepthStencilState;
        _vanillaDepthStencilState = null;
        if (dss is not null)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { dss.Dispose(); } catch { /* ignore */ }
            });
        }
    }

    internal static void ResetStats()
    {
        DrawBlackFrames = 0;
        DrawBlackParallelFrames = 0;
        DrawBlackSpans = 0;
        RenderWallsFrames = 0;
        LastDrawBlackMs = 0.0;
        AvgDrawBlackMs = 0.0;
        PeakDrawBlackMs = 0.0;
    }

    internal static int FindMaxQuantizedUnder(float limit)
    {
        if (limit < 0f)
            return int.MinValue;
        for (int k = 255; k >= 0; k--)
        {
            if ((float)k / 255f <= limit)
                return k;
        }
        return -1;
    }

    private static int FindMinQuantizedAtLeast(float threshold)
    {
        for (int k = 0; k <= 255; k++)
        {
            if ((float)k / 255f >= threshold)
                return k;
        }
        return 256;
    }

    private static int FindMinQuantizedGreater(float threshold)
    {
        for (int k = 0; k <= 255; k++)
        {
            if ((float)k / 255f > threshold)
                return k;
        }
        return 256;
    }

    public static DepthStencilState GetRenderBlackDepthStencilState() =>
        AdamantineConfig.FastRenderBlackEnabled
            ? DepthStencilState.Default
            : (_vanillaDepthStencilState ??= new DepthStencilState { DepthBufferEnable = true });

    public static DepthStencilState GetRenderWallsDepthStencilState()
    {
        if (!AdamantineConfig.FastRenderWallsEnabled)
            return _vanillaDepthStencilState ??= new DepthStencilState { DepthBufferEnable = true };

        RenderWallsFrames++;
        return DepthStencilState.Default;
    }

    private static void PatchRenderBlackDepthStencil(ILContext il)
    {
        if (GetRenderBlackDssMethod is not null)
            RenderBlackIlPatched = PatchDepthStencilInPlace(il, GetRenderBlackDssMethod);
    }

    private static void PatchRenderWallsDepthStencil(ILContext il)
    {
        if (GetRenderWallsDssMethod is not null)
            RenderWallsIlPatched = PatchDepthStencilInPlace(il, GetRenderWallsDssMethod);
    }

    /// <summary>
    /// In-place 4-instruction swap (0 instructions added/removed):
    ///   newobj DepthStencilState::.ctor()
    ///   dup
    ///   ldc.i4.1
    ///   callvirt DepthStencilState::set_DepthBufferEnable(bool)
    /// -> call replacementMethod; nop; nop; nop
    /// Preserves all other mods' On_Main / IL_Main hooks on RenderBlack and RenderWalls.
    /// </summary>
    internal static bool PatchDepthStencilInPlace(ILContext il, MethodInfo replacement)
    {
        var instrs = il.Instrs;
        for (int i = 0; i + 3 < instrs.Count; i++)
        {
            if (instrs[i].OpCode == OpCodes.Newobj &&
                instrs[i].Operand is MethodReference ctor &&
                ctor.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.DepthStencilState" &&
                instrs[i + 1].OpCode == OpCodes.Dup &&
                instrs[i + 2].OpCode == OpCodes.Ldc_I4_1 &&
                instrs[i + 3].OpCode == OpCodes.Callvirt &&
                instrs[i + 3].Operand is MethodReference setter &&
                setter.Name == "set_DepthBufferEnable")
            {
                instrs[i].OpCode = OpCodes.Call;
                instrs[i].Operand = il.Import(replacement);
                instrs[i + 1].OpCode = OpCodes.Nop;
                instrs[i + 1].Operand = null;
                instrs[i + 2].OpCode = OpCodes.Nop;
                instrs[i + 2].Operand = null;
                instrs[i + 3].OpCode = OpCodes.Nop;
                instrs[i + 3].Operand = null;
                return true;
            }
        }
        return false;
    }

    private static void OnDrawBlack(On_Main.orig_DrawBlack orig, Main self, bool force)
    {
        if (!AdamantineConfig.FastRenderBlackEnabled ||
            _sunkenSeaMissing ||
            (_sunkenSeaBiome is not null && Main.BackgroundEnabled && Main.LocalPlayer?.InModBiome(_sunkenSeaBiome) == true) ||
            Main.spriteBatch is null ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out _, out _,
                out Vector3[] colors, out int mapHeight))
        {
            orig(self, force);
            return;
        }

        if (Main.shimmerAlpha == 1f)
            return;

        Texture2D? blackTile = TextureAssets.BlackTile?.Value;
        LiquidRenderer? liquidRenderer = LiquidRenderer.Instance;
        if (blackTile is null || liquidRenderer is null)
        {
            orig(self, force);
            return;
        }

        long t0 = Stopwatch.GetTimestamp();

        bool drawToScreen = Main.drawToScreen;
        Vector2 zero = drawToScreen
            ? Vector2.Zero
            : new Vector2(Main.offScreenRange, Main.offScreenRange);

        int avgColor = (Main.tileColor.R + Main.tileColor.G + Main.tileColor.B) / 3;
        float lightLimit = (float)(avgColor * 0.4) / 255f;
        LightMode mode = Lighting.Mode;
        if (mode == LightMode.Retro)
        {
            lightLimit = Math.Max(0f, (Main.tileColor.R - 55) / 255f);
        }
        else if (mode == LightMode.Trippy)
        {
            lightLimit = Math.Max(0f, (avgColor - 55) / 255f);
        }

        Point overdrawOffset = Main.GetScreenOverdrawOffset();
        int padX = -Main.offScreenRange / 16 + overdrawOffset.X;
        int padY = -Main.offScreenRange / 16 + overdrawOffset.Y;

        int startX = (int)((Main.screenPosition.X - zero.X) / 16f - 1f) + padX;
        int endX = (int)((Main.screenPosition.X + Main.screenWidth + zero.X) / 16f) + 2 - padX;
        int startY = (int)((Main.screenPosition.Y - zero.Y) / 16f - 1f) + padY;
        int endY = (int)((Main.screenPosition.Y + Main.screenHeight + zero.Y) / 16f) + 5 - padY;

        if (startX < 0) startX = padX;
        if (endX > Main.maxTilesX) endX = Main.maxTilesX - padX;
        if (startY < 0) startY = padY;
        if (endY > Main.maxTilesY) endY = Main.maxTilesY - padY;

        int underworldLayer = Main.UnderworldLayer;
        double worldSurface = Main.worldSurface;
        if (!force)
        {
            if (startY < Main.maxTilesY / 2)
            {
                int surfaceLimit = (int)worldSurface + 1;
                endY = Math.Min(endY, surfaceLimit);
                startY = Math.Min(startY, surfaceLimit);
            }
            else
            {
                endY = Math.Max(endY, underworldLayer);
                startY = Math.Max(startY, underworldLayer);
            }
        }

        if (startY >= endY || startX >= endX)
        {
            RecordTime(t0, spans: 0);
            return;
        }

        // Keep exact vanilla early-return quirk at world borders without branching in the inner loop.
        if ((uint)startX >= (uint)Main.maxTilesX ||
            (uint)(endX - 1) >= (uint)Main.maxTilesX ||
            (uint)startY >= (uint)Main.maxTilesY ||
            (uint)(endY - 1) >= (uint)Main.maxTilesY)
        {
            orig(self, force);
            return;
        }

        int rowCount = endY - startY;
        int colCount = endX - startX;
        int maxSpansPerRow = (colCount + 1) / 2 + 1;
        EnsureBuffers(rowCount, maxSpansPerRow);

        BlackSpan[] spans = _spans;
        int[] rowCounts = _rowSpanCounts;
        int[] runStart = _runStart;
        Array.Clear(rowCounts, 0, rowCount);
        Array.Fill(runStart, -1, 0, rowCount);

        float gb = Lighting.GlobalBrightness;
        int baseLimitQ = FindMaxQuantizedUnder(lightLimit);
        int uwLimitQ = UnderworldLimitQ;
        int waterGeQ = WaterGeQ;
        int waterGtQ = WaterGtQ;
        bool liquidEdgeActive = LiquidEdgeRenderer.Active;
        bool showInvis = Main.ShouldShowInvisibleWalls();
        bool[] tileBlockLight = Main.tileBlockLight;
        bool[] tileSolid = Main.tileSolid;
        bool[] tileSolidTop = Main.tileSolidTop;
        bool[] wallTransparent = WallID.Sets.Transparent;
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);

        // Phase A: single-threaded column-major scan on P-core.
        // Both LightMap._colors and Main.tile are column-major, so every read is sequential.
        // Checking brightness FIRST avoids touching Main.tile or HasFullWater on all lit tiles.
        for (int x = startX; x < endX; x++)
        {
            int lx = x - ax;
            bool xInArea = (uint)lx < (uint)aw;
            int colOffset = lx * mapHeight - ay;

            for (int r = 0; r < rowCount; r++)
            {
                int y = startY + r;
                bool isUnderworld = y >= underworldLayer;
                int rowLimitQ = isUnderworld ? uwLimitQ : baseLimitQ;

                int q = 0;
                if (xInArea && (uint)(y - ay) < (uint)ah)
                {
                    Vector3 c = Unsafe.Add(ref cBase, colOffset + y);
                    if (c.X != 0f || c.Y != 0f || c.Z != 0f)
                    {
                        float scaled = (gb * (c.X + c.Y + c.Z) / 3f) * 255f;
                        q = scaled >= 0f ? (int)scaled : (int)MathF.Floor(scaled);
                    }
                }

                if (q > rowLimitQ)
                {
                    int open = runStart[r];
                    if (open >= 0)
                    {
                        spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, x - open);
                        runStart[r] = -1;
                    }
                    continue;
                }

                Tile tile = Main.tile[x, y];
                bool hasFullWater = false;
                bool waterChecked = false;

                if (liquidEdgeActive && q >= waterGeQ)
                {
                    hasFullWater = liquidRenderer.HasFullWater(x, y);
                    waterChecked = true;
                    if (hasFullWater &&
                        (q >= waterGtQ || tile.Slope != SlopeType.Solid || tile.IsHalfBlock))
                    {
                        int open = runStart[r];
                        if (open >= 0)
                        {
                            spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, x - open);
                            runStart[r] = -1;
                        }
                        continue;
                    }
                }

                byte liquid = tile.LiquidAmount;
                bool isSolid = false;
                bool tileActive = tile.HasTile;
                int tt = 0;
                if (tileActive)
                {
                    tt = tile.TileType;
                    if ((uint)tt < (uint)tileSolid.Length && !tile.IsActuated && tileSolid[tt] &&
                        ((uint)tt >= (uint)tileSolidTop.Length || !tileSolidTop[tt]))
                    {
                        isSolid = true;
                    }
                }

                bool isDark = (!isUnderworld && liquid < 250) || isSolid || (liquid >= 200 && q == 0);
                if (!isDark)
                {
                    int open = runStart[r];
                    if (open >= 0)
                    {
                        spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, x - open);
                        runStart[r] = -1;
                    }
                    continue;
                }

                bool opaqueTile = tileActive && (uint)tt < (uint)tileBlockLight.Length && tileBlockLight[tt] &&
                                  (!tile.IsTileInvisible || showInvis);
                int wt = tile.WallType;
                bool opaqueWall = (uint)wt < (uint)wallTransparent.Length && !wallTransparent[wt] &&
                                  (!tile.IsWallInvisible || showInvis);
                if (!opaqueWall && !opaqueTile)
                {
                    int open = runStart[r];
                    if (open >= 0)
                    {
                        spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, x - open);
                        runStart[r] = -1;
                    }
                    continue;
                }

                if (!drawToScreen && wt == 0 && !tile.IsHalfBlock && (double)y > worldSurface)
                {
                    if (!waterChecked)
                        hasFullWater = liquidRenderer.HasFullWater(x, y);
                    if (hasFullWater)
                    {
                        int open = runStart[r];
                        if (open >= 0)
                        {
                            spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, x - open);
                            runStart[r] = -1;
                        }
                        continue;
                    }
                }

                if (runStart[r] < 0)
                    runStart[r] = x;
            }
        }

        // Flush any runs open at endX
        for (int r = 0; r < rowCount; r++)
        {
            int open = runStart[r];
            if (open >= 0)
            {
                spans[r * maxSpansPerRow + rowCounts[r]++] = new BlackSpan(open, endX - open);
            }
        }

        // Phase B (Main Thread only): emit SpriteBatch.Draw sequentially in exact vanilla order
        SpriteBatch sb = Main.spriteBatch;
        float offsetX = -Main.screenPosition.X + zero.X;
        float offsetY = -Main.screenPosition.Y + zero.Y;
        Color black = Color.Black;
        long totalSpans = 0;

        for (int r = 0; r < rowCount; r++)
        {
            int count = rowCounts[r];
            if (count == 0)
                continue;

            int rowBase = r * maxSpansPerRow;
            float drawY = ((startY + r) << 4) + offsetY;
            totalSpans += count;

            for (int i = 0; i < count; i++)
            {
                BlackSpan sp = spans[rowBase + i];
                sb.Draw(
                    blackTile,
                    new Vector2((sp.StartX << 4) + offsetX, drawY),
                    new Rectangle(0, 0, sp.Length << 4, 16),
                    black);
            }
        }

        RecordTime(t0, totalSpans);
    }

    private static void RecordTime(long t0, long spans)
    {
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        TimeLogger.DrawTime(5, ms);

        LastDrawBlackMs = ms;
        AvgDrawBlackMs = DrawBlackFrames == 0 ? ms : AvgDrawBlackMs * 0.95 + ms * 0.05;
        if (ms > PeakDrawBlackMs)
            PeakDrawBlackMs = ms;
        DrawBlackSpans += spans;
        DrawBlackFrames++;
    }

    private static void EnsureBuffers(int rowCount, int maxSpansPerRow)
    {
        int needed = rowCount * maxSpansPerRow;
        if (_spans.Length < needed)
            _spans = new BlackSpan[needed];
        if (_rowSpanCounts.Length < rowCount)
            _rowSpanCounts = new int[rowCount];
        if (_runStart.Length < rowCount)
            _runStart = new int[rowCount];
    }

    /// <summary>
    /// Pure span-run helper exposed for deterministic parity testing in HeadlessTestSuite.
    /// </summary>
    internal static int ComputeSpansForRowTest(
        ReadOnlySpan<float> quantizedBrightness,
        ReadOnlySpan<byte> isDarkAndOpaque,
        int startX,
        int count,
        Span<BlackSpan> outSpans)
    {
        int spanCount = 0;
        for (int i = 0; i < count; i++)
        {
            int runStart = i;
            while (i < count && isDarkAndOpaque[i] != 0)
                i++;
            int len = i - runStart;
            if (len > 0)
                outSpans[spanCount++] = new BlackSpan(startX + runStart, len);
        }
        return spanCount;
    }

    /// <summary>
    /// Pure column-major span helper exposed for parity testing against row-major span output.
    /// </summary>
    internal static void ComputeSpansColumnMajorTest(
        ReadOnlySpan<byte> gridDarkOpaque,
        int startX,
        int colCount,
        int rowCount,
        Span<BlackSpan> outSpans,
        Span<int> outCounts,
        int maxSpansPerRow)
    {
        Span<int> openRun = stackalloc int[rowCount];
        openRun.Fill(-1);
        outCounts.Slice(0, rowCount).Clear();

        for (int c = 0; c < colCount; c++)
        {
            int x = startX + c;
            int colBase = c * rowCount;
            for (int r = 0; r < rowCount; r++)
            {
                if (gridDarkOpaque[colBase + r] != 0)
                {
                    if (openRun[r] < 0)
                        openRun[r] = x;
                }
                else if (openRun[r] >= 0)
                {
                    outSpans[r * maxSpansPerRow + outCounts[r]++] = new BlackSpan(openRun[r], x - openRun[r]);
                    openRun[r] = -1;
                }
            }
        }

        int endX = startX + colCount;
        for (int r = 0; r < rowCount; r++)
        {
            if (openRun[r] >= 0)
                outSpans[r * maxSpansPerRow + outCounts[r]++] = new BlackSpan(openRun[r], endX - openRun[r]);
        }
    }
}

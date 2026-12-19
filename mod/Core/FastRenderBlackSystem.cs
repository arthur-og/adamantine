#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Threading;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes Terraria.Main.DrawBlack and Terraria.Main.RenderBlack with exact vanilla parity
/// (inspired by Not Quite Nitrate's FasterRenderBlack):
/// - Main.RenderBlack: reuses static DepthStencilState.Default instead of allocating a new
///   GPU DepthStencilState resource every single frame.
/// - Main.DrawBlack: eliminates per-frame Stopwatch allocation, reads LightMap._colors directly
///   (zero ILightingEngine virtual dispatch), and splits into:
///     Phase A (parallelizable across E-cores via FastParallel.For): computes horizontal black runs
///     Phase B (Main Thread only): emits SpriteBatch.Draw sequentially (100% thread-safe)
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

    private const int ParallelMinRows = 24;

    private static Action<Main, bool>? _callDrawBlack;
    private static Action<Main>? _callDrawWalls;
    private static ModBiome? _sunkenSeaBiome;
    private static bool _sunkenSeaMissing;
    private static BlackSpan[] _spans = Array.Empty<BlackSpan>();
    private static int[] _rowSpanCounts = Array.Empty<int>();

    // Cached per-frame immutable context for the FastParallel.For delegate (zero closure alloc)
    private static Rectangle _ctxArea;
    private static Vector3[] _ctxColors = Array.Empty<Vector3>();
    private static int _ctxMapHeight;
    private static float _ctxGlobalBrightness;
    private static float _ctxBaseLightLimit;
    private static int _ctxUnderworldLayer;
    private static double _ctxWorldSurface;
    private static int _ctxStartX;
    private static int _ctxEndX;
    private static int _ctxStartY;
    private static int _ctxMaxSpansPerRow;
    private static bool _ctxLiquidEdgeActive;
    private static bool _ctxShowInvis;
    private static bool _ctxDrawToScreen;
    private static LiquidRenderer? _ctxLiquidRenderer;

    private static readonly ParallelForAction ComputeRowRangeAction = ComputeRowRange;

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
        LightMapAccess.EnsureInitialized();

        MethodInfo? drawBlackMethod = typeof(Main).GetMethod(
            "DrawBlack",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (drawBlackMethod is not null)
        {
            _callDrawBlack = drawBlackMethod.CreateDelegate<Action<Main, bool>>();
        }
        else
        {
            Mod.Logger.Warn("[Adamantine] Could not bind Main.DrawBlack; RenderBlack DepthStencilState fix disabled.");
        }

        MethodInfo? drawWallsMethod = typeof(Main).GetMethod(
            "DrawWalls",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (drawWallsMethod is not null)
        {
            _callDrawWalls = drawWallsMethod.CreateDelegate<Action<Main>>();
        }
        else
        {
            Mod.Logger.Warn("[Adamantine] Could not bind Main.DrawWalls; RenderWalls DepthStencilState fix disabled.");
        }

        On_Main.RenderBlack += OnRenderBlack;
        On_Main.RenderWalls += OnRenderWalls;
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

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        On_Main.RenderBlack -= OnRenderBlack;
        On_Main.RenderWalls -= OnRenderWalls;
        On_Main.DrawBlack -= OnDrawBlack;
        _callDrawBlack = null;
        _callDrawWalls = null;
        _sunkenSeaBiome = null;
        _sunkenSeaMissing = false;
        _spans = Array.Empty<BlackSpan>();
        _rowSpanCounts = Array.Empty<int>();
        _ctxColors = Array.Empty<Vector3>();
        _ctxLiquidRenderer = null;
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

    private static void OnRenderBlack(On_Main.orig_RenderBlack orig, Main self)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastRenderBlack) || _callDrawBlack is null)
        {
            orig(self);
            return;
        }

        if (Main.drawToScreen)
            return;

        // Identical to vanilla Main.RenderBlack(), except reusing DepthStencilState.Default
        // (verified bit-identical to new DepthStencilState { DepthBufferEnable = true } in FNA)
        // to eliminate a native GraphicsResource allocation + GC finalizer every frame.
        GraphicsDevice gd = self.GraphicsDevice;
        gd.SetRenderTarget(self.blackTarget);
        gd.DepthStencilState = DepthStencilState.Default;
        gd.Clear(Color.Transparent);
        Main.spriteBatch.Begin();
        _callDrawBlack(self, false);
        TimeLogger.DetailedDrawReset();
        Main.spriteBatch.End();
        TimeLogger.DetailedDrawTime(30);
        gd.SetRenderTarget(null);
    }

    private static void OnRenderWalls(On_Main.orig_RenderWalls orig, Main self)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastRenderWalls) || _callDrawWalls is null)
        {
            orig(self);
            return;
        }

        if (Main.drawToScreen)
            return;

        LightMapAccess.InvalidateGridCache();
        // Identical to vanilla Main.RenderWalls(), except reusing static DepthStencilState.Default
        // instead of allocating a native GraphicsResource every frame.
        GraphicsDevice gd = self.GraphicsDevice;
        gd.SetRenderTarget(self.wallTarget);
        gd.DepthStencilState = DepthStencilState.Default;
        gd.Clear(Color.Transparent);
        Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend);
        Main.tileBatch.Begin();
        if (Main.ignoreErrors)
        {
            try
            {
                _callDrawWalls(self);
            }
            catch (Exception ex)
            {
                TimeLogger.DrawException(ex);
            }
        }
        else
        {
            _callDrawWalls(self);
        }
        TimeLogger.DetailedDrawReset();
        Main.tileBatch.End();
        Main.spriteBatch.End();
        TimeLogger.DetailedDrawTime(32);
        gd.SetRenderTarget(null);
        RenderWallsFrames++;
    }

    private static void OnDrawBlack(On_Main.orig_DrawBlack orig, Main self, bool force)
    {
        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastRenderBlack) ||
            _sunkenSeaMissing ||
            (_sunkenSeaBiome is not null && Main.BackgroundEnabled && Main.LocalPlayer?.InModBiome(_sunkenSeaBiome) == true) ||
            Main.spriteBatch is null ||
            !LightMapAccess.TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int mapHeight))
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

        LightMapAccess.InvalidateGridCache();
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
            RecordTime(t0, usedParallel: false, spans: 0);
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

        _ctxArea = area;
        _ctxColors = colors;
        _ctxMapHeight = mapHeight;
        _ctxGlobalBrightness = Lighting.GlobalBrightness;
        _ctxBaseLightLimit = lightLimit;
        _ctxUnderworldLayer = underworldLayer;
        _ctxWorldSurface = worldSurface;
        _ctxStartX = startX;
        _ctxEndX = endX;
        _ctxStartY = startY;
        _ctxMaxSpansPerRow = maxSpansPerRow;
        _ctxLiquidEdgeActive = LiquidEdgeRenderer.Active;
        _ctxShowInvis = Main.ShouldShowInvisibleWalls();
        _ctxDrawToScreen = drawToScreen;
        _ctxLiquidRenderer = liquidRenderer;

        // Phase A: compute horizontal black run spans (parallel across E-cores when large)
        bool useParallel = rowCount >= ParallelMinRows &&
                           !(cfg?.SingleThreadLightScan ?? false) &&
                           !FastParallel.ForceTasksOnCallingThread;
        if (useParallel)
        {
            FastParallel.For(0, rowCount, ComputeRowRangeAction);
        }
        else
        {
            ComputeRowRange(0, rowCount, null);
        }

        // Phase B (Main Thread only): emit SpriteBatch.Draw sequentially in exact vanilla order
        SpriteBatch sb = Main.spriteBatch;
        float offsetX = -Main.screenPosition.X + zero.X;
        float offsetY = -Main.screenPosition.Y + zero.Y;
        Color black = Color.Black;
        BlackSpan[] spans = _spans;
        int[] rowCounts = _rowSpanCounts;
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

        RecordTime(t0, useParallel, totalSpans);
    }

    private static void RecordTime(long t0, bool usedParallel, long spans)
    {
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        TimeLogger.DrawTime(5, ms);

        LastDrawBlackMs = ms;
        AvgDrawBlackMs = DrawBlackFrames == 0 ? ms : AvgDrawBlackMs * 0.95 + ms * 0.05;
        if (ms > PeakDrawBlackMs)
            PeakDrawBlackMs = ms;
        if (usedParallel)
            DrawBlackParallelFrames++;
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
    }

    private static void ComputeRowRange(int fromInclusive, int toExclusive, object? context)
    {
        Rectangle area = _ctxArea;
        int ax = area.X;
        int ay = area.Y;
        int aw = area.Width;
        int ah = area.Height;
        int mapHeight = _ctxMapHeight;
        float gb = _ctxGlobalBrightness;
        float baseLightLimit = _ctxBaseLightLimit;
        int underworldLayer = _ctxUnderworldLayer;
        double worldSurface = _ctxWorldSurface;
        int startX = _ctxStartX;
        int endX = _ctxEndX;
        int startY = _ctxStartY;
        int maxSpansPerRow = _ctxMaxSpansPerRow;
        bool liquidEdgeActive = _ctxLiquidEdgeActive;
        bool showInvis = _ctxShowInvis;
        bool drawToScreen = _ctxDrawToScreen;
        LiquidRenderer liquidRenderer = _ctxLiquidRenderer!;
        bool[] tileBlockLight = Main.tileBlockLight;
        bool[] wallTransparent = WallID.Sets.Transparent;
        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(_ctxColors);
        BlackSpan[] spans = _spans;
        int[] rowCounts = _rowSpanCounts;

        for (int r = fromInclusive; r < toExclusive; r++)
        {
            int y = startY + r;
            bool isUnderworld = y >= underworldLayer;
            float rowLimit = isUnderworld ? 0.2f : baseLightLimit;
            int ly = y - ay;
            bool yInArea = (uint)ly < (uint)ah;
            int rowBase = r * maxSpansPerRow;
            int spanCount = 0;

            for (int x = startX; x < endX; x++)
            {
                int runStart = x;
                while (x < endX)
                {
                    Tile tile = Main.tile[x, y];
                    float brightness = 0f;
                    if (yInArea)
                    {
                        int lx = x - ax;
                        if ((uint)lx < (uint)aw)
                        {
                            Vector3 c = Unsafe.Add(ref cBase, lx * mapHeight + ly);
                            // Exact vanilla Lighting.Brightness operation order for bit-exact Floor() parity
                            brightness = gb * (c.X + c.Y + c.Z) / 3f;
                        }
                    }

                    // Exact vanilla quantization: Math.Floor(brightness * 255f) / 255f
                    brightness = (float)Math.Floor(brightness * 255f) / 255f;

                    bool hasFullWater = false;
                    bool waterChecked = false;
                    if (liquidEdgeActive)
                    {
                        hasFullWater = liquidRenderer.HasFullWater(x, y);
                        waterChecked = true;
                        if (hasFullWater)
                        {
                            if ((tile.Slope != SlopeType.Solid || tile.IsHalfBlock) && brightness >= 0.019607844f)
                                break;
                            if (brightness > 0.019607844f)
                                break;
                        }
                    }

                    byte liquid = tile.LiquidAmount;
                    bool isDark = brightness <= rowLimit &&
                                  ((!isUnderworld && liquid < 250) ||
                                   WorldGen.SolidTile(tile) ||
                                   (liquid >= 200 && brightness == 0f));

                    if (!isDark)
                        break;

                    bool opaqueTile = tile.HasTile && tileBlockLight[tile.TileType] && (!tile.IsTileInvisible || showInvis);
                    bool opaqueWall = !wallTransparent[tile.WallType] && (!tile.IsWallInvisible || showInvis);
                    if (!opaqueWall && !opaqueTile)
                        break;

                    if (!drawToScreen)
                    {
                        if (!waterChecked)
                            hasFullWater = liquidRenderer.HasFullWater(x, y);
                        if (hasFullWater && tile.WallType == 0 && !tile.IsHalfBlock && (double)y > worldSurface)
                            break;
                    }

                    x++;
                }

                int len = x - runStart;
                if (len > 0)
                {
                    spans[rowBase + spanCount++] = new BlackSpan(runStart, len);
                }
            }

            rowCounts[r] = spanCount;
        }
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
}

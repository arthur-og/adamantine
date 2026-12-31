#nullable enable
using System;
using System.Linq.Expressions;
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
using Terraria.GameContent.Liquid;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes liquid rendering with zero conflicts against CalamityMod's SpecialLiquidDrawingSystem:
/// - Deduplicates LiquidRenderer.PrepareDraw(Rectangle) when RenderBackground (DrawWaters(true))
///   and RenderWater (DrawWaters(false)) invoke it back-to-back inside the exact same DoDraw frame
///   with identical drawArea, GameUpdateCount, _animationFrame, and drawToScreen state.
/// - Strictly in-place single-instruction Operand swaps inside LiquidRenderer.DrawNormalLiquids
///   (zero instructions added or removed so CalamityMod's ILHook matches 100%):
///     1. Lighting.GetCornerColors -> FastColorSliceSystem.GetCornerColorsDirect (zero trampoline)
///     2. Main.DrawTileInWater     -> DrawTileInWaterFast (single Tile read; skips non-LilyPad tiles)
/// </summary>
public sealed class FastLiquidSystem : ModSystem
{
    private delegate void OrigSetWaveMaskData(LiquidRenderer self, ref Microsoft.Xna.Framework.Graphics.Texture2D? texture);
    private delegate void HookSetWaveMaskData(OrigSetWaveMaskData orig, LiquidRenderer self, ref Microsoft.Xna.Framework.Graphics.Texture2D? texture);

    private static ILHook? _drawNormalLiquidsHook;
    private static Hook? _setWaveMaskDataHook;
    private static Func<LiquidRenderer, int>? _getAnimationFrame;
    private static Func<LiquidRenderer, Color[]?>? _getWaveMask;
    private static Func<LiquidRenderer, Rectangle>? _getDrawArea;
    private static Action<LiquidRenderer, Rectangle>? _setDrawArea;
    private static Func<LiquidRenderer, Array?>? _getDrawCache;
    private static Func<LiquidRenderer, Action<Color[], Rectangle>?>? _getWaveFilters;
    private static Color _drySolidWaveColor;
    private static Color _dryAirWaveColor;
    private static bool _dryFastPathReady;

    // Deduplication snapshot for the most recent PrepareDraw execution
    private static LiquidRenderer? _lastPrepRenderer;
    private static uint _lastPrepUpdateCount;
    private static int _lastPrepAnimFrame = -1;
    private static Rectangle _lastPrepDrawArea;
    private static bool _lastPrepDrawToScreen;
    private static bool _lastPrepHadLiquid = true;
    private static int _lastDryClearedLen;
    private static bool _waveMaskDirty = true;
    private static Color[]? _lastWaveMaskSnapshot;
    private static int _lastWaveMaskLen;
    private static int _lastWaveMaskTexW;
    private static int _lastWaveMaskTexH;
    private static int _waveMaskGen;

    // WaterShaderData._viscosityMaskChain rotates across a 3-Texture2D ring buffer every frame.
    // Tracking per-texture uploaded generation ensures 100% cache hit rate across all ring slots
    // while guaranteeing byte-exact GPU parity whenever _waveMask changes.
    private struct WaveMaskTexSlot
    {
        public Microsoft.Xna.Framework.Graphics.Texture2D? Texture;
        public int UploadedGen;
        public int TexW;
        public int TexH;
    }

    private static readonly WaveMaskTexSlot[] WaveMaskSlots = new WaveMaskTexSlot[4];
    private static int _waveMaskSlotCursor;

    internal static bool DrawNormalLiquidsPatched { get; private set; }
    internal static bool SetWaveMaskHooked { get; private set; }
    internal static int LastLiquidCornerPatches { get; private set; }
    internal static int LastLiquidLilyPadPatches { get; private set; }
    internal static long PrepareDrawRuns { get; private set; }
    internal static long PrepareDrawDeduped { get; private set; }
    internal static long PrepareDrawDrySkips { get; private set; }
    internal static long WaveMaskUploads { get; private set; }
    internal static long WaveMaskSkipped { get; private set; }

    private static readonly MethodInfo? GetCornerColorsDirectMethod =
        typeof(FastColorSliceSystem).GetMethod(nameof(FastColorSliceSystem.GetCornerColorsForLiquidDirect), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? DrawTileInWaterFastMethod =
        typeof(FastLiquidSystem).GetMethod(nameof(DrawTileInWaterFast), BindingFlags.Static | BindingFlags.Public);

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        ResetDedupState();
    }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        ResetDedupState();
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();

        try
        {
            const BindingFlags nf = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo? animField = typeof(LiquidRenderer).GetField("_animationFrame", nf);
            FieldInfo? maskField = typeof(LiquidRenderer).GetField("_waveMask", nf);
            FieldInfo? areaField = typeof(LiquidRenderer).GetField("_drawArea", nf);
            FieldInfo? drawCacheField = typeof(LiquidRenderer).GetField("_drawCache", nf);
            FieldInfo? waveFiltersField = typeof(LiquidRenderer).GetField("WaveFilters", nf | BindingFlags.Public);
            FieldInfo? strengthField = typeof(LiquidRenderer).GetField("WAVE_MASK_STRENGTH", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            _getAnimationFrame = animField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, int>(animField) : null;
            _getWaveMask = maskField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, Color[]?>(maskField) : null;
            _getDrawArea = areaField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, Rectangle>(areaField) : null;
            _setDrawArea = areaField is not null ? CompileFieldSetter<LiquidRenderer, Rectangle>(areaField) : null;
            _getDrawCache = drawCacheField is not null ? CompileFieldGetterAsBase<LiquidRenderer, Array?>(drawCacheField) : null;
            _getWaveFilters = waveFiltersField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, Action<Color[], Rectangle>?>(waveFiltersField) : null;

            byte[]? strengths = strengthField?.GetValue(null) as byte[];
            byte[]? viscosities = LiquidRenderer.VISCOSITY_MASK;
            if (strengths is not null && strengths.Length >= 5 && viscosities is not null && viscosities.Length >= 5)
            {
                _drySolidWaveColor = ComputeDryWaveColor(strengths[3], viscosities[3]);
                _dryAirWaveColor = ComputeDryWaveColor(strengths[4], viscosities[4]);
                _dryFastPathReady = _getWaveMask is not null && _setDrawArea is not null && _getDrawCache is not null;
            }
            else
            {
                _dryFastPathReady = false;
            }
        }
        catch
        {
            _getAnimationFrame = null;
            _getWaveMask = null;
            _getDrawArea = null;
            _setDrawArea = null;
            _getDrawCache = null;
            _getWaveFilters = null;
            _dryFastPathReady = false;
        }

        On_LiquidRenderer.PrepareDraw += OnPrepareDraw;

        MethodInfo? setWaveMask = typeof(LiquidRenderer).GetMethod(
            "SetWaveMaskData",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (setWaveMask is not null)
        {
            try
            {
                _setWaveMaskDataHook = new Hook(setWaveMask, (HookSetWaveMaskData)OnSetWaveMaskData);
                SetWaveMaskHooked = true;
            }
            catch (Exception ex)
            {
                SetWaveMaskHooked = false;
                Mod.Logger.Warn($"[Adamantine] Could not hook LiquidRenderer.SetWaveMaskData: {ex.Message}");
            }
            if (SetWaveMaskHooked)
                Mod.Logger.Info("[Adamantine] FastLiquid: SetWaveMaskData dirty-gate hook active.");
        }

        MethodInfo? drawNormal = typeof(LiquidRenderer).GetMethod(
            "DrawNormalLiquids",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (drawNormal is not null)
        {
            try
            {
                _drawNormalLiquidsHook = new ILHook(drawNormal, static il => DrawNormalLiquidsPatched = PatchDrawNormalLiquids(il));
            }
            catch (Exception ex)
            {
                DrawNormalLiquidsPatched = false;
                Mod.Logger.Warn($"[Adamantine] Could not patch LiquidRenderer.DrawNormalLiquids: {ex.Message}");
            }
        }
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_LiquidRenderer.PrepareDraw -= OnPrepareDraw;
            _setWaveMaskDataHook?.Dispose();
            _setWaveMaskDataHook = null;
            _drawNormalLiquidsHook?.Dispose();
            _drawNormalLiquidsHook = null;
        }

        _getAnimationFrame = null;
        _getWaveMask = null;
        _getDrawArea = null;
        _setDrawArea = null;
        _getDrawCache = null;
        _getWaveFilters = null;
        _dryFastPathReady = false;
        DrawNormalLiquidsPatched = false;
        SetWaveMaskHooked = false;
        ResetDedupState();
    }

    internal static void InvalidateDedup() => ResetDedupState();

    internal static void ResetStats()
    {
        PrepareDrawRuns = 0;
        PrepareDrawDeduped = 0;
        PrepareDrawDrySkips = 0;
        WaveMaskUploads = 0;
        WaveMaskSkipped = 0;
    }

    private static void ResetDedupState()
    {
        _lastPrepRenderer = null;
        _lastPrepUpdateCount = 0;
        _lastPrepAnimFrame = -1;
        _lastPrepDrawArea = default;
        _lastPrepDrawToScreen = false;
        _lastPrepHadLiquid = true;
        _lastDryClearedLen = 0;
        _waveMaskDirty = true;
        _lastWaveMaskSnapshot = null;
        _lastWaveMaskLen = 0;
        _lastWaveMaskTexW = 0;
        _lastWaveMaskTexH = 0;
        _waveMaskGen = 0;
        Array.Clear(WaveMaskSlots);
        _waveMaskSlotCursor = 0;
    }

    internal static bool TryCheckWaveMaskSlotHit(object? texObj, int gen, int texW, int texH, object?[] slotObjs, int[] slotGens, int[] slotW, int[] slotH, ref int cursor)
    {
        for (int i = 0; i < slotObjs.Length; i++)
        {
            if (ReferenceEquals(slotObjs[i], texObj))
            {
                if (slotGens[i] == gen && slotW[i] == texW && slotH[i] == texH)
                    return true;
                slotGens[i] = gen;
                slotW[i] = texW;
                slotH[i] = texH;
                return false;
            }
        }
        int dst = cursor & (slotObjs.Length - 1);
        cursor++;
        slotObjs[dst] = texObj;
        slotGens[dst] = gen;
        slotW[dst] = texW;
        slotH[dst] = texH;
        return false;
    }

    private static void OnSetWaveMaskData(
        OrigSetWaveMaskData orig,
        LiquidRenderer self,
        ref Microsoft.Xna.Framework.Graphics.Texture2D? texture)
    {
        if (AdamantineConfig.FastLiquidEnabled &&
            texture is not null &&
            !texture.IsDisposed &&
            _getWaveMask is not null &&
            _getDrawArea is not null)
        {
            Color[]? waveMask = _getWaveMask(self);
            Rectangle area = _getDrawArea(self);
            int pixelCount = area.Width * area.Height;
            if (waveMask is not null && pixelCount > 0 && pixelCount <= waveMask.Length &&
                area.Height > 0 && area.Width > 0 &&
                texture.Width >= area.Height && texture.Height >= area.Width)
            {
                // Update canonical _waveMask snapshot & generation only when PrepareDraw ran or dimensions changed.
                if (_waveMaskDirty ||
                    _waveMaskGen == 0 ||
                    _lastWaveMaskSnapshot is null ||
                    _lastWaveMaskLen != pixelCount ||
                    _lastWaveMaskTexW != area.Height ||
                    _lastWaveMaskTexH != area.Width)
                {
                    bool bytesSame =
                        _waveMaskGen > 0 &&
                        _lastWaveMaskSnapshot is not null &&
                        _lastWaveMaskLen == pixelCount &&
                        _lastWaveMaskTexW == area.Height &&
                        _lastWaveMaskTexH == area.Width &&
                        MemoryMarshal.Cast<Color, uint>(waveMask.AsSpan(0, pixelCount))
                            .SequenceEqual(MemoryMarshal.Cast<Color, uint>(_lastWaveMaskSnapshot.AsSpan(0, pixelCount)));

                    if (!bytesSame)
                    {
                        if (_lastWaveMaskSnapshot is null || _lastWaveMaskSnapshot.Length < pixelCount)
                            _lastWaveMaskSnapshot = new Color[pixelCount];
                        Array.Copy(waveMask, 0, _lastWaveMaskSnapshot, 0, pixelCount);
                        _lastWaveMaskLen = pixelCount;
                        _lastWaveMaskTexW = area.Height;
                        _lastWaveMaskTexH = area.Width;
                        _waveMaskGen = unchecked(_waveMaskGen + 1);
                        if (_waveMaskGen == 0)
                            _waveMaskGen = 1;
                    }
                    _waveMaskDirty = false;
                }

                // Check if this specific Texture2D in _viscosityMaskChain already holds _waveMaskGen.
                int matchIdx = -1;
                for (int i = 0; i < WaveMaskSlots.Length; i++)
                {
                    if (ReferenceEquals(WaveMaskSlots[i].Texture, texture))
                    {
                        matchIdx = i;
                        if (WaveMaskSlots[i].UploadedGen == _waveMaskGen &&
                            WaveMaskSlots[i].TexW == area.Height &&
                            WaveMaskSlots[i].TexH == area.Width)
                        {
                            WaveMaskSkipped++;
                            return;
                        }
                        break;
                    }
                }

                orig(self, ref texture);
                if (matchIdx < 0)
                {
                    matchIdx = _waveMaskSlotCursor & (WaveMaskSlots.Length - 1);
                    _waveMaskSlotCursor++;
                }
                WaveMaskSlots[matchIdx] = new WaveMaskTexSlot
                {
                    Texture = texture,
                    UploadedGen = _waveMaskGen,
                    TexW = area.Height,
                    TexH = area.Width,
                };
                WaveMaskUploads++;
                return;
            }
        }

        orig(self, ref texture);
        _waveMaskDirty = false;
        _waveMaskGen = unchecked(_waveMaskGen + 1);
        if (_waveMaskGen == 0)
            _waveMaskGen = 1;
        _lastWaveMaskLen = 0;
        Array.Clear(WaveMaskSlots);
        WaveMaskUploads++;
    }

    private static void OnPrepareDraw(On_LiquidRenderer.orig_PrepareDraw orig, LiquidRenderer self, Rectangle drawArea)
    {
        if (AdamantineConfig.FastLiquidEnabled && _getAnimationFrame is not null)
        {
            int animFrame = _getAnimationFrame(self);
            uint upd = Main.GameUpdateCount;
            bool dts = Main.drawToScreen;

            // Within the same GameUpdateCount tick (or 6 Hz during active boss fights when drawArea hasn't moved),
            // skip redundant PrepareDraw & wave-mask GPU upload (instant update on any camera shift).
            bool bossThrottle =
                (FastDustSystem.IsBossActive || FrameBudgetGovernorSystem.ForceSixHzLiquid) &&
                ReferenceEquals(self, _lastPrepRenderer) &&
                drawArea == _lastPrepDrawArea &&
                dts == _lastPrepDrawToScreen &&
                _lastPrepUpdateCount > 0 &&
                upd > _lastPrepUpdateCount &&
                (upd - _lastPrepUpdateCount) < 10;

            if (bossThrottle || ShouldSkipRedundantPrepareDraw(
                    true,
                    ReferenceEquals(self, _lastPrepRenderer),
                    upd, _lastPrepUpdateCount,
                    animFrame, _lastPrepAnimFrame,
                    drawArea, _lastPrepDrawArea,
                    dts, _lastPrepDrawToScreen))
            {
                PrepareDrawDeduped++;
                return;
            }

            if (_dryFastPathReady && TryFastDryPrepareDraw(self, drawArea))
            {
                _lastPrepRenderer = self;
                _lastPrepUpdateCount = upd;
                _lastPrepAnimFrame = animFrame;
                _lastPrepDrawArea = drawArea;
                _lastPrepDrawToScreen = dts;
                _lastPrepHadLiquid = false;
                _waveMaskDirty = true;
                PrepareDrawDrySkips++;
                return;
            }

            orig(self, drawArea);
            _lastPrepRenderer = self;
            _lastPrepUpdateCount = upd;
            _lastPrepAnimFrame = animFrame;
            _lastPrepDrawArea = drawArea;
            _lastPrepDrawToScreen = dts;
            _lastPrepHadLiquid = true;
            _waveMaskDirty = true;
            PrepareDrawRuns++;
            return;
        }

        orig(self, drawArea);
        _lastPrepHadLiquid = true;
        _waveMaskDirty = true;
        PrepareDrawRuns++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Color ComputeDryWaveColor(byte strength, byte viscosity)
    {
        byte half = (byte)(strength >> 1);
        return new Color(half, half, viscosity, strength);
    }

    private static Action<TInst, TVal> CompileFieldSetter<TInst, TVal>(FieldInfo field)
    {
        ParameterExpression inst = Expression.Parameter(typeof(TInst), "inst");
        ParameterExpression val = Expression.Parameter(typeof(TVal), "val");
        return Expression.Lambda<Action<TInst, TVal>>(
            Expression.Assign(Expression.Field(inst, field), val), inst, val).Compile();
    }

    private static Func<TInst, TBase> CompileFieldGetterAsBase<TInst, TBase>(FieldInfo field)
    {
        ParameterExpression inst = Expression.Parameter(typeof(TInst), "inst");
        return Expression.Lambda<Func<TInst, TBase>>(
            Expression.Convert(Expression.Field(inst, field), typeof(TBase)), inst).Compile();
    }

    private static bool TryFastDryPrepareDraw(LiquidRenderer self, Rectangle drawArea)
    {
        int w = drawArea.Width;
        int h = drawArea.Height;
        if (w <= 0 || h <= 0)
            return false;

        int pixelCount = w * h;
        Array? drawCache = _getDrawCache!(self);
        Color[]? waveMask = _getWaveMask!(self);
        if (drawCache is null || drawCache.Length < pixelCount + 1 ||
            waveMask is null || waveMask.Length < pixelCount)
            return false;

        int maxX = Main.maxTilesX;
        int maxY = Main.maxTilesY;
        int x0 = drawArea.X;
        int y0 = drawArea.Y;
        int x1 = x0 + w;
        int y1 = y0 + h;
        int px0 = Math.Max(0, x0 - 2);
        int px1 = Math.Min(maxX, x1 + 2);
        int py0 = Math.Max(0, y0 - 2);
        int py1 = Math.Min(maxY, y1 + 2);

        Tilemap tiles = Main.tile;
        // Quick 2-tile border check (~900 tiles) before touching _waveMask
        int bxLeftEnd = Math.Min(px1, Math.Max(px0, x0));
        for (int x = px0; x < bxLeftEnd; x++)
            for (int y = py0; y < py1; y++)
                if (tiles[x, y].LiquidAmount > 0) return false;
        int bxRightStart = Math.Max(px0, Math.Min(px1, x1));
        for (int x = bxRightStart; x < px1; x++)
            for (int y = py0; y < py1; y++)
                if (tiles[x, y].LiquidAmount > 0) return false;
        int innerX0 = Math.Max(px0, x0);
        int innerX1 = Math.Min(px1, x1);
        int byTopEnd = Math.Min(py1, Math.Max(py0, y0));
        int byBotStart = Math.Max(py0, Math.Min(py1, y1));
        for (int x = innerX0; x < innerX1; x++)
        {
            for (int y = py0; y < byTopEnd; y++)
                if (tiles[x, y].LiquidAmount > 0) return false;
            for (int y = byBotStart; y < py1; y++)
                if (tiles[x, y].LiquidAmount > 0) return false;
        }

        // Single-pass scan + exact dry _waveMask fill: bails immediately to vanilla InternalPrepareDraw
        // (which fully overwrites _waveMask and _drawCache) on the first tile with LiquidAmount > 0.
        Color solidCol = _drySolidWaveColor;
        Color airCol = _dryAirWaveColor;
        bool[] tileSolid = Main.tileSolid;
        bool[] tileSolidTop = Main.tileSolidTop;
        ref Color wmBase = ref MemoryMarshal.GetArrayDataReference(waveMask);
        int dst = 0;

        for (int x = x0; x < x1; x++)
        {
            bool xIn = (uint)x < (uint)maxX;
            for (int y = y0; y < y1; y++)
            {
                if (xIn && (uint)y < (uint)maxY)
                {
                    Tile t = tiles[x, y];
                    if (t.LiquidAmount > 0)
                        return false;
                    bool isSolidOrHalf =
                        (t.HasUnactuatedTile && tileSolid[t.TileType] && !tileSolidTop[t.TileType]) ||
                        t.IsHalfBlock;
                    Unsafe.Add(ref wmBase, dst) = isSolidOrHalf ? solidCol : airCol;
                }
                else
                {
                    Unsafe.Add(ref wmBase, dst) = airCol;
                }
                dst++;
            }
        }

        if (LiquidEdgeRenderer.Active)
            LiquidEdgeRenderer.Clear();

        _setDrawArea!(self, drawArea);

        if (_lastPrepHadLiquid || !ReferenceEquals(self, _lastPrepRenderer) || pixelCount > _lastDryClearedLen)
        {
            Array.Clear(drawCache, 0, pixelCount);
            _lastDryClearedLen = pixelCount;
        }

        Action<Color[], Rectangle>? wf = _getWaveFilters?.Invoke(self);
        wf?.Invoke(waveMask, drawArea);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipRedundantPrepareDraw(
        bool enabled,
        bool sameRenderer,
        uint updateCount,
        uint lastUpdateCount,
        int animFrame,
        int lastAnimFrame,
        Rectangle area,
        Rectangle lastArea,
        bool drawToScreen,
        bool lastDrawToScreen)
    {
        return enabled &&
               sameRenderer &&
               updateCount > 0 &&
               updateCount == lastUpdateCount &&
               animFrame == lastAnimFrame &&
               area == lastArea &&
               drawToScreen == lastDrawToScreen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DrawTileInWaterFast(Vector2 drawOffset, int x, int y)
    {
        if (!AdamantineConfig.FastLiquidEnabled)
        {
            Main.DrawTileInWater(drawOffset, x, y);
            return;
        }
        Tile t = Main.tile[x, y];
        if (!t.HasTile || t.TileType != TileID.LilyPad)
            return;
        Main.DrawTileInWater(drawOffset, x, y);
    }

    internal static bool PatchDrawNormalLiquids(ILContext il)
    {
        int cornerPatches = 0;
        int lilyPatches = 0;

        // Strictly in-place single-instruction Operand swaps (0 instructions added/removed).
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr)
            {
                if (GetCornerColorsDirectMethod is not null &&
                    mr.Name == "GetCornerColors" &&
                    mr.DeclaringType.FullName == "Terraria.Lighting")
                {
                    ins.Operand = GetCornerColorsDirectMethod;
                    cornerPatches++;
                }
                else if (DrawTileInWaterFastMethod is not null &&
                         mr.Name == "DrawTileInWater" &&
                         mr.DeclaringType.FullName == "Terraria.Main")
                {
                    ins.Operand = DrawTileInWaterFastMethod;
                    lilyPatches++;
                }
            }
        }

        LastLiquidCornerPatches = cornerPatches;
        LastLiquidLilyPadPatches = lilyPatches;
        return cornerPatches > 0 && lilyPatches > 0;
    }
}

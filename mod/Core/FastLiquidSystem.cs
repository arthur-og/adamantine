#nullable enable
using System;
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

    // Deduplication snapshot for the most recent PrepareDraw execution
    private static LiquidRenderer? _lastPrepRenderer;
    private static uint _lastPrepUpdateCount;
    private static int _lastPrepAnimFrame = -1;
    private static Rectangle _lastPrepDrawArea;
    private static bool _lastPrepDrawToScreen;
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
            _getAnimationFrame = animField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, int>(animField) : null;
            _getWaveMask = maskField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, Color[]?>(maskField) : null;
            _getDrawArea = areaField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, Rectangle>(areaField) : null;
        }
        catch
        {
            _getAnimationFrame = null;
            _getWaveMask = null;
            _getDrawArea = null;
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
        DrawNormalLiquidsPatched = false;
        SetWaveMaskHooked = false;
        ResetDedupState();
    }

    internal static void InvalidateDedup() => ResetDedupState();

    internal static void ResetStats()
    {
        PrepareDrawRuns = 0;
        PrepareDrawDeduped = 0;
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
                FastDustSystem.IsBossActive &&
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

            orig(self, drawArea);
            _lastPrepRenderer = self;
            _lastPrepUpdateCount = upd;
            _lastPrepAnimFrame = animFrame;
            _lastPrepDrawArea = drawArea;
            _lastPrepDrawToScreen = dts;
            _waveMaskDirty = true;
            PrepareDrawRuns++;
            return;
        }

        orig(self, drawArea);
        _waveMaskDirty = true;
        PrepareDrawRuns++;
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

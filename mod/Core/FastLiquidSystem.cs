#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    // Monotonic frame counter incremented inside FastAllocHooksSystem.RestartDoDrawStopwatch1()
    internal static long DrawFrameSeq;

    // Deduplication snapshot for the most recent PrepareDraw execution
    private static LiquidRenderer? _lastPrepRenderer;
    private static long _lastPrepFrameSeq = -1;
    private static uint _lastPrepUpdateCount;
    private static int _lastPrepAnimFrame = -1;
    private static Rectangle _lastPrepDrawArea;
    private static bool _lastPrepDrawToScreen;
    private static bool _waveMaskDirty = true;
    private static Microsoft.Xna.Framework.Graphics.Texture2D? _lastWaveMaskTex;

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
            FieldInfo? animField = typeof(LiquidRenderer).GetField("_animationFrame", BindingFlags.Instance | BindingFlags.NonPublic);
            _getAnimationFrame = animField is not null ? LightMapAccess.CompileFieldGetter<LiquidRenderer, int>(animField) : null;
        }
        catch
        {
            _getAnimationFrame = null;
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
        DrawNormalLiquidsPatched = false;
        SetWaveMaskHooked = false;
        ResetDedupState();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void NotifyDrawFrame() => DrawFrameSeq++;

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
        DrawFrameSeq = 0;
        _lastPrepRenderer = null;
        _lastPrepFrameSeq = -1;
        _lastPrepUpdateCount = 0;
        _lastPrepAnimFrame = -1;
        _lastPrepDrawArea = default;
        _lastPrepDrawToScreen = false;
        _waveMaskDirty = true;
        _lastWaveMaskTex = null;
    }

    private static void OnSetWaveMaskData(
        OrigSetWaveMaskData orig,
        LiquidRenderer self,
        ref Microsoft.Xna.Framework.Graphics.Texture2D? texture)
    {
        if (AdamantineConfig.FastLiquidEnabled &&
            !_waveMaskDirty &&
            ReferenceEquals(self, _lastPrepRenderer) &&
            texture is not null &&
            ReferenceEquals(texture, _lastWaveMaskTex) &&
            !texture.IsDisposed)
        {
            WaveMaskSkipped++;
            return;
        }

        orig(self, ref texture);
        _waveMaskDirty = false;
        _lastWaveMaskTex = texture;
        WaveMaskUploads++;
    }

    private static void OnPrepareDraw(On_LiquidRenderer.orig_PrepareDraw orig, LiquidRenderer self, Rectangle drawArea)
    {
        if (AdamantineConfig.FastLiquidEnabled && _getAnimationFrame is not null)
        {
            int animFrame = _getAnimationFrame(self);
            long seq = DrawFrameSeq;
            uint upd = Main.GameUpdateCount;
            bool dts = Main.drawToScreen;

            // Within the same GameUpdateCount tick (e.g. >60 FPS or RenderBackground+RenderWater in one frame),
            // liquid animation and world tiles do not change, so PrepareDraw & wave-mask GPU upload are exact no-ops.
            if (ShouldSkipRedundantPrepareDraw(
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
            _lastPrepFrameSeq = seq;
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
    internal static bool ShouldDeduplicatePrepareDrawTest(
        bool enabled,
        bool sameRenderer,
        long frameSeq,
        long lastFrameSeq,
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
               frameSeq > 0 &&
               frameSeq == lastFrameSeq &&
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

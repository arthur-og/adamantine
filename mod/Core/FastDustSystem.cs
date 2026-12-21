#nullable enable
using System;
using System.Reflection;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Zero-copy, single-pass particle pressure guard for both normal play and extreme scenarios
/// (e.g. 50x Blood Moon spawn rates, bullet-hell boss fights, 6000 active dust / 600 gore).
/// - Culls off-screen cosmetic dust beyond DustCullPaddingPx.
/// - Applies a soft on-screen cosmetic dust cap (MaxOnScreenCosmeticDust) when saturated.
/// - Culls far off-screen Gore sprites (which otherwise fill all 600 slots and collide with tiles).
/// Never culls dust with customData (boss telegraphs) or dust types in the protected bitset.
/// </summary>
public sealed class FastDustSystem : ModSystem
{
    private const int ProtectedWords = 32; // Covers 2048 dust type IDs
    private const float GoreExtraPaddingPx = 160f;
    private const int DustDrawMarginPx = 128;
    private const float GoreDrawMarginPx = 160f;
    private const float CombatTextDrawMarginPx = 200f;

    private static readonly MethodInfo? TightenDustRectMethod =
        typeof(FastDustSystem).GetMethod(nameof(ComputeTightDustDrawRect), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ShouldSkipGoreDrawMethod =
        typeof(FastDustSystem).GetMethod(nameof(ShouldSkipGoreDraw), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ShouldSkipCombatTextDrawMethod =
        typeof(FastDustSystem).GetMethod(nameof(ShouldSkipCombatTextDraw), BindingFlags.Static | BindingFlags.Public);

    private static ulong[]? _protectedBitset;
    private static bool _hasProtectedDust;
    private static int _lastActiveDust = 400;
    private static int _lastActiveGore = 40;
    private static int _estimatedActiveDust;
    private static int _effectiveDustCap = 2400;
    private static float _dustViewMinX;
    private static float _dustViewMinY;
    private static float _dustViewMaxX;
    private static float _dustViewMaxY;
    private static bool _dustViewBoundsValid;
    private static int _dustTick;
    private static int _goreTick;
    private static int _bossProbeTick;
    private static bool _isBossActive;

    internal static bool DrawDustIlPatched { get; private set; }
    internal static bool DrawGoreIlPatched { get; private set; }
    internal static bool DrawCombatTextIlPatched { get; private set; }
    internal static bool IsBossActive => _isBossActive;
    internal static long TotalCulledDust { get; private set; }
    internal static long TotalThinnedDust { get; private set; }
    internal static long TotalCulledGore { get; private set; }
    internal static long NewDustOffscreenSkipped { get; private set; }
    internal static long NewDustCapSkipped { get; private set; }
    internal static long BatchTicks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _protectedBitset = new ulong[ProtectedWords];
        _hasProtectedDust = false;
        DrawDustIlPatched = false;
        DrawGoreIlPatched = false;
        DrawCombatTextIlPatched = false;
        AdamantineConfig.RefreshCachedFlags();
        ResetStats();
        IL_Main.DrawDust += OnIlDrawDust;
        IL_Main.DrawGore += OnIlDrawGore;
        IL_Main.DoDraw += OnIlDoDrawCombatText;
        On_Dust.NewDust += OnDustNewDust;
    }

    public override void OnWorldUnload()
    {
        _isBossActive = false;
        _bossProbeTick = 0;
        _lastActiveDust = 400;
        _lastActiveGore = 40;
        _estimatedActiveDust = 0;
        _dustViewBoundsValid = false;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            IL_Main.DrawDust -= OnIlDrawDust;
            IL_Main.DrawGore -= OnIlDrawGore;
            IL_Main.DoDraw -= OnIlDoDrawCombatText;
            On_Dust.NewDust -= OnDustNewDust;
        }
        DrawDustIlPatched = false;
        DrawGoreIlPatched = false;
        DrawCombatTextIlPatched = false;
        _protectedBitset = null;
        _isBossActive = false;
        _dustViewBoundsValid = false;
    }

    private static int OnDustNewDust(
        On_Dust.orig_NewDust orig,
        Vector2 Position,
        int Width,
        int Height,
        int Type,
        float SpeedX,
        float SpeedY,
        int Alpha,
        Color newColor,
        float Scale)
    {
        if (AdamantineConfig.FastDustCullingEnabled && !Main.gameMenu && _dustViewBoundsValid)
        {
            // Never suppress protected dust types (telegraphs/gameplay cues)
            bool isProtected = false;
            if (_hasProtectedDust && _protectedBitset is not null && Type >= 0)
            {
                int word = Type >> 6;
                if (word < _protectedBitset.Length && (_protectedBitset[word] & (1UL << (Type & 63))) != 0)
                    isProtected = true;
            }

            if (!isProtected)
            {
                // 1. Off-screen early reject: avoids O(6000) Main.dust scan, WorldGen & RNG for particles
                //    that PreUpdateDusts() would cull on the next tick anyway.
                if (Position.X + Width < _dustViewMinX || Position.X > _dustViewMaxX ||
                    Position.Y + Height < _dustViewMinY || Position.Y > _dustViewMaxY)
                {
                    NewDustOffscreenSkipped++;
                    return Math.Min(6000, Main.dust.Length - 1);
                }

                // 2. Heavy-saturation early reject: when already >2x effective cosmetic cap,
                //    skip throwaway spawns instead of scanning saturated slots just to thin them next tick.
                int cap = _effectiveDustCap;
                if (cap > 0 && _estimatedActiveDust >= cap * 2)
                {
                    NewDustCapSkipped++;
                    return Math.Min(6000, Main.dust.Length - 1);
                }
            }
        }

        int idx = orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale);
        if (idx < 6000)
            _estimatedActiveDust++;
        return idx;
    }

    private static void OnIlDrawDust(ILContext il)
    {
        DrawDustIlPatched = PatchDrawDustRect(il);
    }

    private static void OnIlDrawGore(ILContext il)
    {
        DrawGoreIlPatched = PatchDrawGoreCull(il);
    }

    private static void OnIlDoDrawCombatText(ILContext il)
    {
        DrawCombatTextIlPatched = PatchCombatTextCull(il);
    }

    internal static bool PatchDrawGoreCull(ILContext il)
    {
        if (ShouldSkipGoreDrawMethod is null)
            return false;

        var c = new ILCursor(il);
        int idxLoc = -1;
        ILLabel? continueLabel = null;
        if (c.TryGotoNext(MoveType.After,
                i => i.MatchLdsfld("Terraria.Main", "gore"),
                i => i.MatchLdloc(out idxLoc),
                i => i.OpCode == OpCodes.Ldelem_Ref,
                i => i.MatchLdfld("Terraria.Gore", "type"),
                i => i.MatchLdcI4(0),
                i => i.MatchBle(out continueLabel)) &&
            idxLoc >= 0 && continueLabel is not null)
        {
            c.Emit(OpCodes.Ldloc, il.Body.Variables[idxLoc]);
            c.Emit(OpCodes.Call, ShouldSkipGoreDrawMethod);
            c.Emit(OpCodes.Brtrue, continueLabel);
            return true;
        }
        return false;
    }

    internal static bool PatchCombatTextCull(ILContext il)
    {
        if (ShouldSkipCombatTextDrawMethod is null)
            return false;

        var c = new ILCursor(il);
        int idxLoc = -1;
        ILLabel? continueLabel = null;
        if (c.TryGotoNext(MoveType.After,
                i => i.MatchLdsfld("Terraria.Main", "combatText"),
                i => i.MatchLdloc(out idxLoc),
                i => i.OpCode == OpCodes.Ldelem_Ref,
                i => i.MatchLdfld("Terraria.CombatText", "active"),
                i => i.MatchBrfalse(out continueLabel)) &&
            idxLoc >= 0 && continueLabel is not null)
        {
            c.Emit(OpCodes.Ldloc, il.Body.Variables[idxLoc]);
            c.Emit(OpCodes.Call, ShouldSkipCombatTextDrawMethod);
            c.Emit(OpCodes.Brtrue, continueLabel);
            return true;
        }
        return false;
    }

    public static bool ShouldSkipGoreDraw(int index)
    {
        if (!AdamantineConfig.FastGoreCullingEnabled)
            return false;

        Gore[]? gores = Main.gore;
        if (gores is null || (uint)index >= (uint)gores.Length)
            return false;

        Gore? g = gores[index];
        if (g is null)
            return false;

        int t = g.type;
        if ((uint)t < (uint)GoreID.Sets.DrawBehind.Length && GoreID.Sets.DrawBehind[t])
            return false; // Preserve Main.drawBackGore flag

        ComputeExpandedViewBounds(GoreDrawMarginPx, out float minX, out float minY, out float maxX, out float maxY);
        float gx = g.position.X;
        float gy = g.position.Y;
        return gx < minX || gx > maxX || gy < minY || gy > maxY;
    }

    public static bool ShouldSkipCombatTextDraw(int index)
    {
        if (!AdamantineConfig.MasterEnabled)
            return false;

        CombatText[]? texts = Main.combatText;
        if (texts is null || (uint)index >= (uint)texts.Length)
            return false;

        CombatText? ct = texts[index];
        if (ct is null)
            return false;

        ComputeExpandedViewBounds(CombatTextDrawMarginPx, out float minX, out float minY, out float maxX, out float maxY);
        float cx = ct.position.X;
        float cy = ct.position.Y;
        return cx < minX || cx > maxX || cy < minY || cy > maxY;
    }

    /// <summary>
    /// Tightens Main.DrawDust()'s absurd vanilla +/-1000px (+/-1050px) draw rectangle (~4.5x screen area)
    /// to a zoom-aware viewport + 128px margin, skipping Lighting.GetColor, shader SpriteBatch flushes,
    /// and SpriteBatch.Draw for completely off-screen dust while keeping 100% of simulation intact.
    /// </summary>
    internal static bool PatchDrawDustRect(ILContext il)
    {
        if (TightenDustRectMethod is null)
            return false;

        var c = new ILCursor(il);
        // Match: ldloc.0; stloc.1 right after the second Rectangle::.ctor(int,int,int,int)
        if (c.TryGotoNext(MoveType.After,
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == ".ctor" &&
                     mr.DeclaringType.FullName == "Microsoft.Xna.Framework.Rectangle" &&
                     mr.Parameters.Count == 4,
                i => i.OpCode == OpCodes.Ldloc_0,
                i => i.OpCode == OpCodes.Stloc_1))
        {
            c.Emit(OpCodes.Ldloc_0);
            c.Emit(OpCodes.Call, TightenDustRectMethod);
            c.Emit(OpCodes.Dup);
            c.Emit(OpCodes.Stloc_0);
            c.Emit(OpCodes.Stloc_1);
            return true;
        }
        return false;
    }

    public static Rectangle ComputeTightDustDrawRect(Rectangle vanillaRect)
    {
        if (!AdamantineConfig.FastDustCullingEnabled)
            return vanillaRect;

        return ComputeTightDustDrawRectCore(
            Main.screenPosition.X,
            Main.screenPosition.Y,
            Main.screenWidth,
            Main.screenHeight,
            Main.GameViewMatrix.Zoom.X,
            Main.GameViewMatrix.Zoom.Y,
            DustDrawMarginPx);
    }

    internal static Rectangle ComputeTightDustDrawRectCore(
        float screenX,
        float screenY,
        int screenW,
        int screenH,
        float zoomX,
        float zoomY,
        int marginPx)
    {
        int extraX = zoomX > 0.05f && zoomX < 1f ? (int)MathF.Ceiling(screenW * 0.5f * (1f / zoomX - 1f)) : 0;
        int extraY = zoomY > 0.05f && zoomY < 1f ? (int)MathF.Ceiling(screenH * 0.5f * (1f / zoomY - 1f)) : 0;
        int padX = marginPx + extraX;
        int padY = marginPx + extraY;
        return new Rectangle(
            (int)screenX - padX,
            (int)screenY - padY,
            screenW + padX * 2,
            screenH + padY * 2);
    }

    internal static int ComputeEffectiveDustCap(int normalCap, int bossCap, bool bossAutoBoost, bool bossActive)
    {
        if (!bossAutoBoost || !bossActive)
            return normalCap;
        if (normalCap <= 0)
            return bossCap;
        return Math.Min(normalCap, bossCap);
    }

    private static void RefreshBossActive()
    {
        if (!AdamantineConfig.BossAutoBoostEnabled)
        {
            _isBossActive = false;
            return;
        }

        if ((++_bossProbeTick & 15) != 1)
            return;

        bool found = false;
        NPC[]? npcs = Main.npc;
        if (npcs is not null)
        {
            int limit = Math.Min(npcs.Length, Main.maxNPCs);
            for (int i = 0; i < limit; i++)
            {
                NPC? npc = npcs[i];
                if (npc is not null && npc.active && (npc.boss || NPCID.Sets.ShouldBeCountedAsBoss[npc.type]))
                {
                    found = true;
                    break;
                }
            }
        }
        _isBossActive = found;
    }

    internal static void ResetStats()
    {
        TotalCulledDust = 0;
        TotalThinnedDust = 0;
        TotalCulledGore = 0;
        NewDustOffscreenSkipped = 0;
        NewDustCapSkipped = 0;
        BatchTicks = 0;
        _lastActiveDust = 400;
        _lastActiveGore = 40;
        _estimatedActiveDust = 0;
        _dustViewBoundsValid = false;
        _dustTick = 0;
        _goreTick = 0;
    }

    private static void ComputeExpandedViewBounds(
        float pad,
        out float minX,
        out float minY,
        out float maxX,
        out float maxY)
    {
        float scrW = Main.screenWidth;
        float scrH = Main.screenHeight;
        float extraX = 0f;
        float extraY = 0f;
        Microsoft.Xna.Framework.Vector2 zoom = Main.GameViewMatrix.Zoom;
        if (zoom.X > 0.05f && zoom.X < 1f)
            extraX = scrW * 0.5f * (1f / zoom.X - 1f);
        if (zoom.Y > 0.05f && zoom.Y < 1f)
            extraY = scrH * 0.5f * (1f / zoom.Y - 1f);

        minX = Main.screenPosition.X - pad - extraX;
        minY = Main.screenPosition.Y - pad - extraY;
        maxX = Main.screenPosition.X + scrW + pad + extraX;
        maxY = Main.screenPosition.Y + scrH + pad + extraY;
    }

    public override void PreUpdateGores()
    {
        if (Main.dedServ || !AdamantineConfig.FastGoreCullingEnabled)
            return;

        if (_lastActiveGore < 40 && (++_goreTick & 3) != 0)
            return;

        var cfg = AdamantineConfig.Instance;
        float pad = (cfg?.DustCullPaddingPx ?? 240f) + GoreExtraPaddingPx;
        ComputeExpandedViewBounds(pad, out float minX, out float minY, out float maxX, out float maxY);
        CullOffScreenGore(minX, minY, maxX, maxY);
    }

    public override void PreUpdateDusts()
    {
        if (Main.dedServ || !AdamantineConfig.FastDustCullingEnabled || _protectedBitset is null)
            return;

        var cfg = AdamantineConfig.Instance;
        float pad = cfg?.DustCullPaddingPx ?? 240f;
        ComputeExpandedViewBounds(pad, out float minX, out float minY, out float maxX, out float maxY);
        // Always refresh spawn-guard bounds every tick so teleports/dashes never hit stale screen coords.
        _dustViewMinX = minX - 128f;
        _dustViewMinY = minY - 128f;
        _dustViewMaxX = maxX + 128f;
        _dustViewMaxY = maxY + 128f;
        _dustViewBoundsValid = true;

        if (_lastActiveDust < 400 && (++_dustTick & 3) != 0)
            return;

        RefreshBossActive();
        int effectiveCap = ComputeEffectiveDustCap(
            cfg?.MaxOnScreenCosmeticDust ?? 2400,
            cfg?.BossCosmeticDustCap ?? 800,
            AdamantineConfig.BossAutoBoostEnabled,
            _isBossActive);
        _effectiveDustCap = effectiveCap;
        CullAndCapDust(
            minX,
            minY,
            maxX,
            maxY,
            effectiveCap,
            _protectedBitset,
            _hasProtectedDust);

        BatchTicks++;
    }

    private static void CullAndCapDust(
        float minX,
        float minY,
        float maxX,
        float maxY,
        int maxOnScreenCosmetic,
        ulong[] protectedBits,
        bool hasProtected)
    {
        Dust[] dusts = Main.dust;
        int limit = Math.Min(dusts.Length, 6000);
        int protectedLen = protectedBits.Length;
        int culledOffscreen = 0;
        int onScreenCosmetic = 0;

        for (int i = 0; i < limit; i++)
        {
            Dust d = dusts[i];
            if (d is null || !d.active || d.customData is not null)
                continue;

            if (hasProtected)
            {
                int dtype = d.type;
                if (dtype >= 0)
                {
                    int word = dtype >> 6;
                    if (word < protectedLen && (protectedBits[word] & (1UL << (dtype & 63))) != 0)
                        continue;
                }
            }

            float x = d.position.X;
            float y = d.position.Y;
            if (x < minX || x > maxX || y < minY || y > maxY)
            {
                d.active = false;
                culledOffscreen++;
                continue;
            }

            onScreenCosmetic++;
        }

        _lastActiveDust = onScreenCosmetic;
        _estimatedActiveDust = onScreenCosmetic;
        TotalCulledDust += culledOffscreen;

        // Soft on-screen cap: only triggers under extreme saturation (e.g. 50x Blood Moon / dense spam).
        // Uses an integer Bresenham accumulator to thin exactly `excess` cosmetic particles evenly
        // in a single pass, even when active count exceeds 2x the cap, while leaving boss/customData untouched.
        if (maxOnScreenCosmetic > 0 && onScreenCosmetic > maxOnScreenCosmetic)
        {
            int excess = onScreenCosmetic - maxOnScreenCosmetic;
            int thinned = 0;
            int acc = onScreenCosmetic;

            for (int i = 0; i < limit && thinned < excess; i++)
            {
                Dust d = dusts[i];
                if (d is null || !d.active || d.customData is not null)
                    continue;

                if (hasProtected)
                {
                    int dtype = d.type;
                    if (dtype >= 0)
                    {
                        int word = dtype >> 6;
                        if (word < protectedLen && (protectedBits[word] & (1UL << (dtype & 63))) != 0)
                            continue;
                    }
                }

                acc += excess;
                if (acc >= onScreenCosmetic)
                {
                    acc -= onScreenCosmetic;
                    d.active = false;
                    thinned++;
                }
            }

            _lastActiveDust = onScreenCosmetic - thinned;
            _estimatedActiveDust = _lastActiveDust;
            TotalThinnedDust += thinned;
        }
    }

    private static void CullOffScreenGore(float minX, float minY, float maxX, float maxY)
    {
        Gore[] gores = Main.gore;
        int limit = Math.Min(gores.Length, Main.maxGore);
        int culled = 0;
        int remaining = 0;

        for (int i = 0; i < limit; i++)
        {
            Gore g = gores[i];
            if (g is null || !g.active)
                continue;

            float x = g.position.X;
            float y = g.position.Y;
            if (x < minX || x > maxX || y < minY || y > maxY)
            {
                g.active = false;
                culled++;
            }
            else
            {
                remaining++;
            }
        }

        _lastActiveGore = remaining;
        TotalCulledGore += culled;
    }

    internal static (int CulledOffscreen, int Thinned) EvaluateDustPolicyTest(
        bool[] active,
        bool[] hasCustomData,
        bool[] isInView,
        int maxOnScreenCosmetic)
    {
        int culled = 0;
        int onScreen = 0;
        for (int i = 0; i < active.Length; i++)
        {
            if (!active[i] || hasCustomData[i])
                continue;
            if (!isInView[i])
            {
                active[i] = false;
                culled++;
            }
            else
            {
                onScreen++;
            }
        }

        int thinned = 0;
        if (maxOnScreenCosmetic > 0 && onScreen > maxOnScreenCosmetic)
        {
            int excess = onScreen - maxOnScreenCosmetic;
            int acc = onScreen;
            for (int i = 0; i < active.Length && thinned < excess; i++)
            {
                if (!active[i] || hasCustomData[i])
                    continue;
                acc += excess;
                if (acc >= onScreen)
                {
                    acc -= onScreen;
                    active[i] = false;
                    thinned++;
                }
            }
        }

        return (culled, thinned);
    }
}

#nullable enable
using System;
using Adamantine.Config;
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
    private static ulong[]? _protectedBitset;
    private static bool _hasProtectedDust;
    private static int _lastActiveDust = 400;
    private static int _lastActiveGore = 40;
    private static int _dustTick;
    private static int _goreTick;
    private static int _bossProbeTick;
    private static bool _isBossActive;

    internal static bool IsBossActive => _isBossActive;
    internal static long TotalCulledDust { get; private set; }
    internal static long TotalThinnedDust { get; private set; }
    internal static long TotalCulledGore { get; private set; }
    internal static long BatchTicks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _protectedBitset = new ulong[ProtectedWords];
        _hasProtectedDust = false;
        AdamantineConfig.RefreshCachedFlags();
        ResetStats();
    }

    public override void OnWorldUnload()
    {
        _isBossActive = false;
        _bossProbeTick = 0;
        _lastActiveDust = 400;
        _lastActiveGore = 40;
    }

    public override void Unload()
    {
        _protectedBitset = null;
        _isBossActive = false;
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
        BatchTicks = 0;
        _lastActiveDust = 400;
        _lastActiveGore = 40;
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

        if (_lastActiveDust < 400 && (++_dustTick & 3) != 0)
            return;

        var cfg = AdamantineConfig.Instance;
        RefreshBossActive();
        float pad = cfg?.DustCullPaddingPx ?? 240f;
        int effectiveCap = ComputeEffectiveDustCap(
            cfg?.MaxOnScreenCosmeticDust ?? 2400,
            cfg?.BossCosmeticDustCap ?? 800,
            AdamantineConfig.BossAutoBoostEnabled,
            _isBossActive);
        ComputeExpandedViewBounds(pad, out float minX, out float minY, out float maxX, out float maxY);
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

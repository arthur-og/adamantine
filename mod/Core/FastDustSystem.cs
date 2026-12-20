#nullable enable
using System;
using Adamantine.Config;
using Terraria;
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

    internal static long TotalCulledDust { get; private set; }
    internal static long TotalThinnedDust { get; private set; }
    internal static long TotalCulledGore { get; private set; }
    internal static long BatchTicks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _protectedBitset = new ulong[ProtectedWords];
        ResetStats();
    }

    public override void Unload()
    {
        _protectedBitset = null;
    }

    internal static void ResetStats()
    {
        TotalCulledDust = 0;
        TotalThinnedDust = 0;
        TotalCulledGore = 0;
        BatchTicks = 0;
    }

    public override void PreUpdateGores()
    {
        if (Main.dedServ)
            return;

        var cfg = AdamantineConfig.Instance;
        if (cfg is not null && !cfg.EnableFastGoreCulling)
            return;

        float pad = (cfg?.DustCullPaddingPx ?? 240f) + GoreExtraPaddingPx;
        CullOffScreenGore(
            Main.screenPosition.X - pad,
            Main.screenPosition.Y - pad,
            Main.screenPosition.X + Main.screenWidth + pad,
            Main.screenPosition.Y + Main.screenHeight + pad);
    }

    public override void PreUpdateDusts()
    {
        if (Main.dedServ)
            return;

        var cfg = AdamantineConfig.Instance;
        if ((cfg is not null && !cfg.EnableFastDustCulling) || _protectedBitset is null)
            return;

        float pad = cfg?.DustCullPaddingPx ?? 240f;
        CullAndCapDust(
            Main.screenPosition.X - pad,
            Main.screenPosition.Y - pad,
            Main.screenPosition.X + Main.screenWidth + pad,
            Main.screenPosition.Y + Main.screenHeight + pad,
            cfg?.MaxOnScreenCosmeticDust ?? 2400,
            _protectedBitset);

        BatchTicks++;
    }

    private static void CullAndCapDust(
        float minX,
        float minY,
        float maxX,
        float maxY,
        int maxOnScreenCosmetic,
        ulong[] protectedBits)
    {
        Dust[] dusts = Main.dust;
        int limit = dusts.Length;
        int protectedLen = protectedBits.Length;
        int culledOffscreen = 0;
        int onScreenCosmetic = 0;

        for (int i = 0; i < limit; i++)
        {
            Dust d = dusts[i];
            if (d is null || !d.active || d.customData is not null)
                continue;

            int dtype = d.type;
            if (dtype >= 0)
            {
                int word = dtype >> 6;
                if (word < protectedLen && (protectedBits[word] & (1UL << (dtype & 63))) != 0)
                    continue;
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

        TotalCulledDust += culledOffscreen;

        // Soft on-screen cap: only triggers under extreme saturation (e.g. 50x Blood Moon / dense spam).
        // Uses an integer Bresenham accumulator to thin exactly `excess` cosmetic particles evenly
        // in a single pass, even when active count exceeds 2x the cap, while leaving boss/customData untouched.
        if (maxOnScreenCosmetic > 0 && onScreenCosmetic > maxOnScreenCosmetic)
        {
            int excess = onScreenCosmetic - maxOnScreenCosmetic;
            int thinned = 0;
            int acc = onScreenCosmetic; // Ensure the first eligible particle follows evenly from index 0

            for (int i = 0; i < limit && thinned < excess; i++)
            {
                Dust d = dusts[i];
                if (d is null || !d.active || d.customData is not null)
                    continue;

                int dtype = d.type;
                if (dtype >= 0)
                {
                    int word = dtype >> 6;
                    if (word < protectedLen && (protectedBits[word] & (1UL << (dtype & 63))) != 0)
                        continue;
                }

                acc += excess;
                if (acc >= onScreenCosmetic)
                {
                    acc -= onScreenCosmetic;
                    d.active = false;
                    thinned++;
                }
            }

            TotalThinnedDust += thinned;
        }
    }

    private static void CullOffScreenGore(float minX, float minY, float maxX, float maxY)
    {
        Gore[] gores = Main.gore;
        int limit = Math.Min(gores.Length, Main.maxGore);
        int culled = 0;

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
        }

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

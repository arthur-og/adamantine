#nullable enable
using System;
using Adamantine.Config;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Zero-copy, single-pass off-screen cosmetic dust culling.
/// Runs inline in C# (zero struct copies, zero FFI/lock overhead per tick).
/// Never culls dust with customData (often used by Calamity/modded boss telegraphs)
/// or dust types marked in the protected bitset.
/// </summary>
public sealed class FastDustSystem : ModSystem
{
    private const int ProtectedWords = 32; // Covers 2048 dust type IDs
    private static ulong[]? _protectedBitset;

    internal static long TotalCulledDust { get; private set; }
    internal static long BatchTicks { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _protectedBitset = new ulong[ProtectedWords];
        TotalCulledDust = 0;
        BatchTicks = 0;
    }

    public override void Unload()
    {
        _protectedBitset = null;
    }

    public override void PostUpdateDusts()
    {
        if (Main.dedServ)
            return;

        var cfg = AdamantineConfig.Instance;
        if (cfg is not null && !cfg.EnableFastDustCulling)
            return;

        ulong[]? protectedBits = _protectedBitset;
        if (protectedBits is null)
            return;

        float pad = cfg?.DustCullPaddingPx ?? 480f;
        float minX = Main.screenPosition.X - pad;
        float minY = Main.screenPosition.Y - pad;
        float maxX = Main.screenPosition.X + Main.screenWidth + pad;
        float maxY = Main.screenPosition.Y + Main.screenHeight + pad;

        Dust[] dusts = Main.dust;
        int limit = dusts.Length;
        int protectedLen = protectedBits.Length;
        int culledThisTick = 0;

        for (int i = 0; i < limit; i++)
        {
            Dust d = dusts[i];
            if (d is null || !d.active || d.customData is not null)
                continue;

            float x = d.position.X;
            float y = d.position.Y;
            if (x >= minX && x <= maxX && y >= minY && y <= maxY)
                continue;

            int dtype = d.type;
            if (dtype >= 0)
            {
                int word = dtype >> 6;
                if (word < protectedLen && (protectedBits[word] & (1UL << (dtype & 63))) != 0)
                    continue;
            }

            d.active = false;
            culledThisTick++;
        }

        TotalCulledDust += culledThisTick;
        BatchTicks++;
    }
}

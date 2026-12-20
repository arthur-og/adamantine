#nullable enable
using System;
using System.Reflection;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Rebuilds a per-tick 256-bit (4x u64) NPC spatial hash grid in 1 batched FFI call.
/// Consumers query the shared bitset inline in C# with zero per-projectile FFI crossings.
/// </summary>
public sealed class SpatialGridSystem : ModSystem
{
    internal const int GridW = 32;
    internal const int GridH = 20;
    internal const float CellSize = 128f;
    private const int WordsPerCell = 4;

    private static AdmNpcBounds[]? _npcScratch;
    private static ulong[]? _bitsets;
    private static bool[]? _hasCustomColliding;
    private static float _originX;
    private static float _originY;
    private static bool _hasValidGrid;

    internal static long RebuiltTicks { get; private set; }
    internal static int LastActiveNpcCount { get; private set; }
    internal static int CustomCollidingProjectileTypes { get; private set; }

    private static bool _hasGlobalCollidingHook;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _npcScratch = new AdmNpcBounds[Main.maxNPCs];
        _bitsets = new ulong[GridW * GridH * WordsPerCell];
        _hasCustomColliding = null;
        _hasGlobalCollidingHook = false;
        _hasValidGrid = false;
        RebuiltTicks = 0;
        LastActiveNpcCount = 0;
        CustomCollidingProjectileTypes = 0;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        int count = ProjectileLoader.ProjectileCount;
        bool[] custom = new bool[count];
        int flagged = 0;

        MethodInfo? baseColliding = typeof(ModProjectile).GetMethod(
            nameof(ModProjectile.Colliding),
            BindingFlags.Instance | BindingFlags.Public);

        for (int type = 0; type < count; type++)
        {
            ModProjectile? mp = ProjectileLoader.GetProjectile(type);
            if (mp is null || baseColliding is null)
                continue;

            MethodInfo? impl = mp.GetType().GetMethod(
                nameof(ModProjectile.Colliding),
                BindingFlags.Instance | BindingFlags.Public);
            if (impl is not null && impl.DeclaringType != typeof(ModProjectile))
            {
                custom[type] = true;
                flagged++;
            }
        }

        _hasCustomColliding = custom;
        CustomCollidingProjectileTypes = flagged;

        // If any GlobalProjectile overrides Colliding, hitbox-only bounds culling is unsafe.
        _hasGlobalCollidingHook = false;
        FieldInfo? hookField = typeof(ProjectileLoader).GetField(
            "HookColliding",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (hookField?.GetValue(null) is object hookList)
        {
            MethodInfo? enumerate = hookList.GetType().GetMethod("Enumerate", Type.EmptyTypes);
            if (enumerate is not null)
            {
                object? enumerator = enumerate.Invoke(hookList, null);
                if (enumerator is not null)
                {
                    MethodInfo? moveNext = enumerator.GetType().GetMethod("MoveNext", Type.EmptyTypes);
                    if (moveNext is not null && moveNext.Invoke(enumerator, null) is true)
                        _hasGlobalCollidingHook = true;
                }
            }
        }
    }

    public override void OnWorldUnload()
    {
        _hasValidGrid = false;
        LastActiveNpcCount = 0;
    }

    public override void Unload()
    {
        _npcScratch = null;
        _bitsets = null;
        _hasCustomColliding = null;
        _hasGlobalCollidingHook = false;
        _hasValidGrid = false;
    }

    /// <summary>
    /// Returns true only for projectiles whose collision is strictly bounded by proj.Hitbox
    /// (excludes modded lasers/whips overriding ModProjectile.Colliding or GlobalProjectile.Colliding).
    /// </summary>
    internal static bool CanUseFastBounds(Projectile proj)
    {
        if (_hasGlobalCollidingHook)
            return false;

        bool[]? custom = _hasCustomColliding;
        if (custom is null)
            return false;

        int t = proj.type;
        return t >= 0 && t < custom.Length && !custom[t];
    }

    public override unsafe void PreUpdateProjectiles()
    {
        _hasValidGrid = false;
        if (Main.dedServ)
            return;

        var cfg = AdamantineConfig.Instance;
        if (!AdamantineConfig.MasterEnabled || cfg is null || !cfg.EnableSpatialGrid || !EngineHost.IsInitialized)
            return;

        if (_npcScratch is null || _bitsets is null)
            return;

        // Anchor grid around current camera on client
        Vector2 center = Main.screenPosition + new Vector2(Main.screenWidth * 0.5f, Main.screenHeight * 0.5f);

        _originX = center.X - (GridW * CellSize * 0.5f);
        _originY = center.Y - (GridH * CellSize * 0.5f);

        int count = 0;
        NPC[] npcs = Main.npc;
        int limit = Math.Min(npcs.Length, Main.maxNPCs);
        for (int i = 0; i < limit; i++)
        {
            NPC npc = npcs[i];
            if (npc is null || !npc.active)
                continue;

            _npcScratch[count++] = new AdmNpcBounds
            {
                MinX = npc.position.X,
                MinY = npc.position.Y,
                MaxX = npc.position.X + npc.width,
                MaxY = npc.position.Y + npc.height,
                NpcIndex = (uint)i,
            };
        }

        LastActiveNpcCount = count;

        fixed (AdmNpcBounds* pNpcs = _npcScratch)
        fixed (ulong* pBits = _bitsets)
        {
            if (EngineHost.TrySpatialRebuild(
                    pNpcs,
                    (uint)count,
                    _originX,
                    _originY,
                    CellSize,
                    GridW,
                    GridH,
                    pBits,
                    (uint)_bitsets.Length,
                    out _))
            {
                _hasValidGrid = true;
                RebuiltTicks++;
            }
        }
    }

    /// <summary>
    /// Queries candidate NPC bitmask for a world-space hitbox in pure C# (zero FFI).
    /// Returns false if the hitbox falls outside the active grid window (caller falls back to full scan).
    /// </summary>
    internal static bool TryQueryCandidates(
        Rectangle hitbox,
        out ulong w0,
        out ulong w1,
        out ulong w2,
        out ulong w3)
    {
        w0 = w1 = w2 = w3 = 0;
        if (!_hasValidGrid || _bitsets is null)
            return false;

        int x0 = (int)MathF.Floor((hitbox.Left - _originX) / CellSize);
        int y0 = (int)MathF.Floor((hitbox.Top - _originY) / CellSize);
        int x1 = (int)MathF.Floor((hitbox.Right - _originX) / CellSize);
        int y1 = (int)MathF.Floor((hitbox.Bottom - _originY) / CellSize);

        if (x0 < 0 || y0 < 0 || x1 >= GridW || y1 >= GridH)
            return false;

        for (int cy = y0; cy <= y1; cy++)
        {
            int rowBase = cy * GridW;
            for (int cx = x0; cx <= x1; cx++)
            {
                int off = (rowBase + cx) * WordsPerCell;
                w0 |= _bitsets[off + 0];
                w1 |= _bitsets[off + 1];
                w2 |= _bitsets[off + 2];
                w3 |= _bitsets[off + 3];
            }
        }
        return true;
    }
}

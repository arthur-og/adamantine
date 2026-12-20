#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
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
/// Rebuilds a per-tick 256-bit (4x u64) NPC spatial hash grid in 1 batched FFI call.
/// Consumers query the shared bitset inline in C# with zero per-projectile FFI crossings.
/// </summary>
public sealed class SpatialGridSystem : ModSystem
{
    internal const int GridW = 64;
    internal const int GridH = 40;
    internal const float CellSize = 128f;
    private const float InvCellSize = 1f / CellSize;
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
    private static ulong _curW0;
    private static ulong _curW1;
    private static ulong _curW2;
    private static ulong _curW3;

    private static readonly MethodInfo? BeginDamageScanMethod =
        typeof(SpatialGridSystem).GetMethod(nameof(BeginDamageScan), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? IsNpcCandidateMethod =
        typeof(SpatialGridSystem).GetMethod(nameof(IsNpcCandidate), BindingFlags.Static | BindingFlags.Public);

    // Exact complete set of vanilla Projectile.Colliding special-case type IDs (verified via Mono.Cecil on tModLoader.dll)
    private static readonly int[] VanillaSpecialCollidingTypes =
    {
        85, 455, 461, 464, 466, 537, 580, 598, 607, 611, 614, 623, 632, 636, 642, 661,
        684, 686, 687, 697, 699, 707, 711, 756, 758, 802, 842, 871, 872, 877, 878, 879,
        919, 923, 927, 932, 933, 938, 939, 940, 941, 942, 943, 944, 945, 961, 963, 973, 974, 985
    };

    internal static bool DamageIlPatched { get; private set; }
    internal static long DamageEmptySkips { get; private set; }
    internal static long DamageFilteredScans { get; private set; }
    internal static long DamageCustomFallbacks { get; private set; }
    internal static long DamageOobFallbacks { get; private set; }
    internal static long DamageFallbacks => DamageCustomFallbacks + DamageOobFallbacks;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _npcScratch = new AdmNpcBounds[Main.maxNPCs];
        _bitsets = new ulong[GridW * GridH * WordsPerCell];
        _hasCustomColliding = null;
        _hasGlobalCollidingHook = false;
        _hasValidGrid = false;
        DamageIlPatched = false;
        ResetStats();
        CustomCollidingProjectileTypes = 0;

        IL_Projectile.Damage += OnIlProjectileDamage;
    }

    internal static void ResetStats()
    {
        RebuiltTicks = 0;
        LastActiveNpcCount = 0;
        DamageEmptySkips = 0;
        DamageFilteredScans = 0;
        DamageCustomFallbacks = 0;
        DamageOobFallbacks = 0;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        int count = ProjectileLoader.ProjectileCount;
        bool[] custom = new bool[count];
        int flagged = 0;

        // Exclude all vanilla whips and special-case Projectile.Colliding types
        bool[] isWhip = ProjectileID.Sets.IsAWhip;
        for (int t = 0; t < count; t++)
        {
            if ((uint)t < (uint)isWhip.Length && isWhip[t])
            {
                custom[t] = true;
                flagged++;
            }
        }
        foreach (int vt in VanillaSpecialCollidingTypes)
        {
            if ((uint)vt < (uint)count && !custom[vt])
            {
                custom[vt] = true;
                flagged++;
            }
        }

        MethodInfo? baseColliding = typeof(ModProjectile).GetMethod(
            nameof(ModProjectile.Colliding),
            BindingFlags.Instance | BindingFlags.Public);

        for (int type = 0; type < count; type++)
        {
            if (custom[type])
                continue;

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
        try
        {
            FieldInfo? hookField = typeof(ProjectileLoader).GetField(
                "HookColliding",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (hookField?.GetValue(null) is Terraria.ModLoader.Core.GlobalHookList<GlobalProjectile> hookList)
            {
                _hasGlobalCollidingHook = !hookList.Enumerate().IsEmpty;
            }
        }
        catch
        {
            // Fail safe: disable fast bounds culling if hook list cannot be inspected.
            _hasGlobalCollidingHook = true;
        }
    }

    public override void OnWorldUnload()
    {
        _hasValidGrid = false;
        LastActiveNpcCount = 0;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
            IL_Projectile.Damage -= OnIlProjectileDamage;
        DamageIlPatched = false;
        _npcScratch = null;
        _bitsets = null;
        _hasCustomColliding = null;
        _hasGlobalCollidingHook = false;
        _hasValidGrid = false;
    }

    private static void OnIlProjectileDamage(ILContext il)
    {
        DamageIlPatched = PatchProjectileDamage(il);
    }

    /// <summary>
    /// Surgical ILHook on Projectile.Damage()'s 0..199 NPC collision loop:
    /// - Before loop entry: queries 256-bit spatial bitset for myRect (V_1).
    ///   Returns 0 (fallback), 1 (use bitset filter), or 2 (0 candidate NPCs -> skip entire 200-iter loop).
    /// - Inside loop after Main.npc[i].active check: skips non-candidate NPCs in O(1) bit test.
    /// Zero instructions removed; safe alongside Calamity's Projectile.Damage ILHooks.
    /// </summary>
    internal static bool PatchProjectileDamage(ILContext il)
    {
        if (BeginDamageScanMethod is null || IsNpcCandidateMethod is null)
            return false;

        var c = new ILCursor(il);
        int npcIdxLoc = -1;
        ILLabel? continueLabel = null;
        ILLabel? loopCondLabel = null;

        // Locate the 0..199 NPC loop header:
        //   ldc.i4.0; stloc.s V_15; br loopCond; ldsfld Main::npc; ldloc.s V_15; ldelem.ref; ldfld Entity::active; brfalse continueLabel
        if (!c.TryGotoNext(MoveType.Before,
                i => i.OpCode == OpCodes.Ldc_I4_0,
                i => i.MatchStloc(out npcIdxLoc),
                i => i.MatchBr(out loopCondLabel),
                i => i.MatchLdsfld("Terraria.Main", "npc"),
                i => i.MatchLdloc(npcIdxLoc),
                i => i.OpCode == OpCodes.Ldelem_Ref,
                i => i.MatchLdfld("Terraria.Entity", "active"),
                i => i.MatchBrfalse(out continueLabel)) ||
            npcIdxLoc < 0 || continueLabel is null || loopCondLabel is null || loopCondLabel.Target is null)
        {
            return false;
        }

        // Find the first Rectangle local (myRect, V_1 in vanilla tML)
        VariableDefinition? myRectVar = null;
        for (int v = 0; v < il.Body.Variables.Count; v++)
        {
            if (il.Body.Variables[v].VariableType.FullName == "Microsoft.Xna.Framework.Rectangle")
            {
                myRectVar = il.Body.Variables[v];
                break;
            }
        }
        if (myRectVar is null)
            return false;

        // Locate the instruction immediately AFTER the loop's closing brtrue (at loopCondLabel)
        var cEnd = new ILCursor(il);
        cEnd.Goto(loopCondLabel.Target, MoveType.Before);
        if (!cEnd.TryGotoNext(MoveType.After, i => i.OpCode == OpCodes.Brtrue || i.OpCode == OpCodes.Brtrue_S))
            return false;
        ILLabel afterLoopLabel = cEnd.MarkLabel();

        var modeVar = new VariableDefinition(il.Import(typeof(int)));
        il.Body.Variables.Add(modeVar);

        // 1. Before ldc.i4.0; stloc.s V_15: compute spatial scan mode (0=fallback, 1=filter, 2=skip all 200)
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldloc, myRectVar);
        c.Emit(OpCodes.Call, BeginDamageScanMethod);
        c.Emit(OpCodes.Stloc, modeVar);
        c.Emit(OpCodes.Ldloc, modeVar);
        c.Emit(OpCodes.Ldc_I4_2);
        c.Emit(OpCodes.Beq, afterLoopLabel);

        // 2. Advance past the 8 matched instructions (right after brfalse continueLabel)
        c.Index += 8;
        ILLabel keepGoingLabel = c.DefineLabel();
        c.Emit(OpCodes.Ldloc, modeVar);
        c.Emit(OpCodes.Brfalse_S, keepGoingLabel);
        c.Emit(OpCodes.Ldloc, il.Body.Variables[npcIdxLoc]);
        c.Emit(OpCodes.Call, IsNpcCandidateMethod);
        c.Emit(OpCodes.Brfalse, continueLabel);
        c.MarkLabel(keepGoingLabel);
        return true;
    }

    /// <summary>
    /// Returns: 0 = fallback to vanilla 0..199 scan, 1 = filter loop by bitset, 2 = zero candidates (skip loop).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BeginDamageScan(Projectile proj, Rectangle myRect)
    {
        if (!_hasValidGrid || !AdamantineConfig.SpatialGridEnabled || !CanUseFastBounds(proj))
        {
            DamageCustomFallbacks++;
            return 0;
        }

        if (LastActiveNpcCount == 0)
        {
            DamageEmptySkips++;
            return 2;
        }

        if (!TryQueryCandidates(myRect, out ulong w0, out ulong w1, out ulong w2, out ulong w3))
        {
            DamageOobFallbacks++;
            return 0;
        }

        if ((w0 | w1 | w2 | w3) == 0UL)
        {
            DamageEmptySkips++;
            return 2;
        }

        _curW0 = w0;
        _curW1 = w1;
        _curW2 = w2;
        _curW3 = w3;
        DamageFilteredScans++;
        return 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNpcCandidate(int npcIndex)
    {
        ulong word = (npcIndex >> 6) switch
        {
            0 => _curW0,
            1 => _curW1,
            2 => _curW2,
            _ => _curW3,
        };
        return (word & (1UL << (npcIndex & 63))) != 0UL;
    }

    /// <summary>
    /// Returns true only for projectiles whose collision is strictly bounded by proj.Hitbox
    /// (excludes vanilla special Colliding types/aiStyles and modded ModProjectile/GlobalProjectile.Colliding).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanUseFastBounds(Projectile proj)
    {
        if (_hasGlobalCollidingHook)
            return false;

        int aiStyle = proj.aiStyle;
        if (aiStyle is 15 or 19 or 137 or 190)
            return false;

        bool[]? custom = _hasCustomColliding;
        if (custom is null)
            return false;

        int t = proj.type;
        return (uint)t < (uint)custom.Length && !custom[t];
    }

    public override unsafe void PreUpdateProjectiles()
    {
        _hasValidGrid = false;
        if (Main.dedServ)
            return;

        if (!AdamantineConfig.SpatialGridEnabled || !EngineHost.IsInitialized)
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

            // Union npc.position with npc.position + npc.netOffset (+ 16px safety pad) so MP netOffset never misses.
            float x0 = npc.position.X;
            float y0 = npc.position.Y;
            float ox = npc.netOffset.X;
            float oy = npc.netOffset.Y;
            float minX = MathF.Min(x0, x0 + ox) - 16f;
            float minY = MathF.Min(y0, y0 + oy) - 16f;
            float maxX = MathF.Max(x0, x0 + ox) + npc.width + 16f;
            float maxY = MathF.Max(y0, y0 + oy) + npc.height + 16f;

            _npcScratch[count++] = new AdmNpcBounds
            {
                MinX = minX,
                MinY = minY,
                MaxX = maxX,
                MaxY = maxY,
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

        int x0 = (int)MathF.Floor((hitbox.Left - _originX) * InvCellSize);
        int y0 = (int)MathF.Floor((hitbox.Top - _originY) * InvCellSize);
        int x1 = (int)MathF.Floor((hitbox.Right - _originX) * InvCellSize);
        int y1 = (int)MathF.Floor((hitbox.Bottom - _originY) * InvCellSize);

        if ((uint)x0 >= GridW || (uint)y0 >= GridH || (uint)x1 >= GridW || (uint)y1 >= GridH)
            return false;

        ulong[] bits = _bitsets;
        if (x0 == x1 && y0 == y1)
        {
            int off = (y0 * GridW + x0) * WordsPerCell;
            w0 = bits[off + 0];
            w1 = bits[off + 1];
            w2 = bits[off + 2];
            w3 = bits[off + 3];
            return true;
        }

        for (int cy = y0; cy <= y1; cy++)
        {
            int rowBase = cy * GridW;
            for (int cx = x0; cx <= x1; cx++)
            {
                int off = (rowBase + cx) * WordsPerCell;
                w0 |= bits[off + 0];
                w1 |= bits[off + 1];
                w2 |= bits[off + 2];
                w3 |= bits[off + 3];
            }
        }
        return true;
    }
}

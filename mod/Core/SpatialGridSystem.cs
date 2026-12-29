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
/// Rebuilds a per-tick 256-bit (4x u64) NPC spatial hash grid using an L1-resident C# dirty-cell
/// clear (~2-4 KB/tick, zero P/Invoke lock overhead; native adm_spatial_rebuild remains exported in
/// ABI v1 and parity-tested in HeadlessTestSuite Suite 3). Consumers query the shared bitset inline
/// inside Projectile.Damage via stack-local SpatialCursor and BitOperations.TrailingZeroCount.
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
    private static int[]? _dirtyCells;
    private static bool[]? _cellMarked;
    private static int _dirtyCount;
    private static bool[]? _hasCustomColliding;
    private static float _originX;
    private static float _originY;
    private static bool _hasValidGrid;

    internal static long RebuiltTicks { get; private set; }
    internal static int LastActiveNpcCount { get; private set; }
    internal static int CustomCollidingProjectileTypes { get; private set; }

    public struct SpatialCursor
    {
        public ulong W0;
        public ulong W1;
        public ulong W2;
        public ulong W3;
    }

    private static bool _hasGlobalCollidingHook;

    private static readonly MethodInfo? BeginDamageScanMethod =
        typeof(SpatialGridSystem).GetMethod(nameof(BeginDamageScan), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? AdvanceCandidateMethod =
        typeof(SpatialGridSystem).GetMethod(nameof(AdvanceCandidate), BindingFlags.Static | BindingFlags.Public);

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
        _dirtyCells = new int[GridW * GridH];
        _cellMarked = new bool[GridW * GridH];
        _dirtyCount = 0;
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

        Type[] collidingParamTypes = { typeof(Rectangle), typeof(Rectangle) };
        MethodInfo? baseColliding = typeof(ModProjectile).GetMethod(
            nameof(ModProjectile.Colliding),
            BindingFlags.Instance | BindingFlags.Public,
            binder: null,
            types: collidingParamTypes,
            modifiers: null);

        for (int type = 0; type < count; type++)
        {
            if (custom[type])
                continue;

            ModProjectile? mp = ProjectileLoader.GetProjectile(type);
            if (mp is null || baseColliding is null)
                continue;

            try
            {
                MethodInfo? impl = mp.GetType().GetMethod(
                    nameof(ModProjectile.Colliding),
                    BindingFlags.Instance | BindingFlags.Public,
                    binder: null,
                    types: collidingParamTypes,
                    modifiers: null);
                if (impl is not null && impl.DeclaringType != typeof(ModProjectile))
                {
                    custom[type] = true;
                    flagged++;
                }
            }
            catch
            {
                // Fail safe: exclude projectile type if reflection cannot inspect Colliding cleanly.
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
        if (_bitsets is not null && _dirtyCells is not null && _cellMarked is not null)
        {
            for (int d = 0; d < _dirtyCount; d++)
            {
                int cell = _dirtyCells[d];
                _cellMarked[cell] = false;
                int off = cell * WordsPerCell;
                _bitsets[off + 0] = 0;
                _bitsets[off + 1] = 0;
                _bitsets[off + 2] = 0;
                _bitsets[off + 3] = 0;
            }
        }
        _dirtyCount = 0;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
            IL_Projectile.Damage -= OnIlProjectileDamage;
        DamageIlPatched = false;
        _npcScratch = null;
        _bitsets = null;
        _dirtyCells = null;
        _cellMarked = null;
        _dirtyCount = 0;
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
    /// - Before loop entry: queries 256-bit spatial bitset for myRect (V_1) into a stack-local
    ///   SpatialCursor (100% re-entrancy safe). Returns 0 (fallback), 1 (tzcnt bitset iteration),
    ///   or 2 (0 candidate NPCs -> skip entire 200-iter loop).
    /// - At loopCondLabel (after label, before `i < 200`): when mode == 1, advances `i` directly
    ///   to the next set bit via BitOperations.TrailingZeroCount (visiting only popcount(bitset)
    ///   candidates instead of all 200 Main.npc slots).
    /// Zero instructions removed; loop body untouched; safe alongside Calamity's Projectile.Damage ILHooks.
    /// </summary>
    internal static bool PatchProjectileDamage(ILContext il)
    {
        if (BeginDamageScanMethod is null || AdvanceCandidateMethod is null)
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
        var cursorVar = new VariableDefinition(il.Import(typeof(SpatialCursor)));
        il.Body.Variables.Add(modeVar);
        il.Body.Variables.Add(cursorVar);

        // 1. Before ldc.i4.0; stloc.s V_i: compute spatial scan mode (0=fallback, 1=tzcnt, 2=skip all 200)
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldloc, myRectVar);
        c.Emit(OpCodes.Ldloca, cursorVar);
        c.Emit(OpCodes.Call, BeginDamageScanMethod);
        c.Emit(OpCodes.Stloc, modeVar);
        c.Emit(OpCodes.Ldloc, modeVar);
        c.Emit(OpCodes.Ldc_I4_2);
        c.Emit(OpCodes.Beq, afterLoopLabel);

        // 2. At loopCondLabel (MoveType.AfterLabel so both initial `br loopCondLabel` and `i++` fallthrough hit it):
        //    if (mode != 0) V_i = AdvanceCandidate(ref cursor, V_i);
        var cCond = new ILCursor(il);
        cCond.Goto(loopCondLabel.Target, MoveType.AfterLabel);
        ILLabel runCondLabel = cCond.DefineLabel();
        cCond.Emit(OpCodes.Ldloc, modeVar);
        cCond.Emit(OpCodes.Brfalse_S, runCondLabel);
        cCond.Emit(OpCodes.Ldloca, cursorVar);
        cCond.Emit(OpCodes.Ldloc, il.Body.Variables[npcIdxLoc]);
        cCond.Emit(OpCodes.Call, AdvanceCandidateMethod);
        cCond.Emit(OpCodes.Stloc, il.Body.Variables[npcIdxLoc]);
        cCond.MarkLabel(runCondLabel);
        return true;
    }

    /// <summary>
    /// Returns: 0 = fallback to vanilla 0..199 scan, 1 = tzcnt bitset iteration, 2 = zero candidates (skip loop).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BeginDamageScan(Projectile proj, Rectangle myRect, out SpatialCursor cursor)
    {
        if (!_hasValidGrid || !AdamantineConfig.SpatialGridEnabled || !CanUseFastBounds(proj))
        {
            cursor = default;
            DamageCustomFallbacks++;
            return 0;
        }

        if (LastActiveNpcCount == 0)
        {
            cursor = default;
            DamageEmptySkips++;
            return 2;
        }

        if (!TryQueryCandidates(myRect, out ulong w0, out ulong w1, out ulong w2, out ulong w3))
        {
            cursor = default;
            DamageOobFallbacks++;
            return 0;
        }

        if ((w0 | w1 | w2 | w3) == 0UL)
        {
            cursor = default;
            DamageEmptySkips++;
            return 2;
        }

        cursor.W0 = w0;
        cursor.W1 = w1;
        cursor.W2 = w2;
        cursor.W3 = w3;
        DamageFilteredScans++;
        return 1;
    }

    /// <summary>
    /// Pops and returns the lowest set candidate NPC index >= minIndex (0..199) in O(1) via tzcnt,
    /// or returns 200 when no candidates remain.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AdvanceCandidate(ref SpatialCursor cursor, int minIndex)
    {
        if ((uint)minIndex >= 200u)
            return minIndex;

        while (true)
        {
            int idx;
            if (cursor.W0 != 0UL)
            {
                idx = System.Numerics.BitOperations.TrailingZeroCount(cursor.W0);
                cursor.W0 &= cursor.W0 - 1UL;
            }
            else if (cursor.W1 != 0UL)
            {
                idx = 64 + System.Numerics.BitOperations.TrailingZeroCount(cursor.W1);
                cursor.W1 &= cursor.W1 - 1UL;
            }
            else if (cursor.W2 != 0UL)
            {
                idx = 128 + System.Numerics.BitOperations.TrailingZeroCount(cursor.W2);
                cursor.W2 &= cursor.W2 - 1UL;
            }
            else if (cursor.W3 != 0UL)
            {
                idx = 192 + System.Numerics.BitOperations.TrailingZeroCount(cursor.W3);
                cursor.W3 &= cursor.W3 - 1UL;
            }
            else
            {
                return 200;
            }

            if (idx >= minIndex)
                return idx;
        }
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

    public override void PreUpdateProjectiles()
    {
        _hasValidGrid = false;
        if (Main.dedServ)
            return;

        if (!AdamantineConfig.SpatialGridEnabled)
        {
            FastModCompatSystem.SyncSummonersProjectileAiHook(true);
            return;
        }

        ulong[]? bits = _bitsets;
        int[]? dirty = _dirtyCells;
        bool[]? marked = _cellMarked;
        if (bits is null || dirty is null || marked is null)
            return;

        // Clear only the cells touched on the previous tick (~2-4 KB in L1 instead of 80 KB zero-fill + RWLock/PInvoke).
        int prevDirty = _dirtyCount;
        for (int d = 0; d < prevDirty; d++)
        {
            int cell = dirty[d];
            marked[cell] = false;
            int off = cell * WordsPerCell;
            bits[off + 0] = 0;
            bits[off + 1] = 0;
            bits[off + 2] = 0;
            bits[off + 3] = 0;
        }
        int dirtyCount = 0;

        // Anchor grid around current camera on client
        Vector2 center = Main.screenPosition + new Vector2(Main.screenWidth * 0.5f, Main.screenHeight * 0.5f);
        float originX = center.X - (GridW * CellSize * 0.5f);
        float originY = center.Y - (GridH * CellSize * 0.5f);
        _originX = originX;
        _originY = originY;

        const int maxCx = GridW - 1;
        const int maxCy = GridH - 1;
        int count = 0;
        int minionTargetType = FastModCompatSystem.CachedMinionTargetType;
        bool hasMinionTarget = false;
        NPC[] npcs = Main.npc;
        int limit = Math.Min(npcs.Length, Math.Min(Main.maxNPCs, 256));
        for (int i = 0; i < limit; i++)
        {
            NPC npc = npcs[i];
            if (npc is null || !npc.active)
                continue;

            count++;
            if (npc.type == minionTargetType)
                hasMinionTarget = true;

            // Union npc.position with npc.position + npc.netOffset (+ 16px safety pad) so MP netOffset never misses.
            float x0 = npc.position.X;
            float y0 = npc.position.Y;
            float ox = npc.netOffset.X;
            float oy = npc.netOffset.Y;
            float minX = MathF.Min(x0, x0 + ox) - 16f;
            float minY = MathF.Min(y0, y0 + oy) - 16f;
            float maxX = MathF.Max(x0, x0 + ox) + npc.width + 16f;
            float maxY = MathF.Max(y0, y0 + oy) + npc.height + 16f;

            if (!float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY) ||
                maxX < minX || maxY < minY)
            {
                continue;
            }

            int cx0 = (int)MathF.Floor((minX - originX) * InvCellSize);
            int cy0 = (int)MathF.Floor((minY - originY) * InvCellSize);
            int cx1 = (int)MathF.Floor((maxX - originX) * InvCellSize);
            int cy1 = (int)MathF.Floor((maxY - originY) * InvCellSize);
            if (cx1 < 0 || cy1 < 0 || cx0 > maxCx || cy0 > maxCy)
                continue;

            if (cx0 < 0) cx0 = 0;
            if (cy0 < 0) cy0 = 0;
            if (cx1 > maxCx) cx1 = maxCx;
            if (cy1 > maxCy) cy1 = maxCy;

            int word = i >> 6;
            ulong bit = 1UL << (i & 63);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int rowBase = cy * GridW;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int cell = rowBase + cx;
                    if (!marked[cell])
                    {
                        marked[cell] = true;
                        dirty[dirtyCount++] = cell;
                    }
                    bits[cell * WordsPerCell + word] |= bit;
                }
            }
        }

        _dirtyCount = dirtyCount;
        LastActiveNpcCount = count;
        _hasValidGrid = true;
        RebuiltTicks++;
        FastModCompatSystem.SyncSummonersProjectileAiHook(hasMinionTarget);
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
        if (LastActiveNpcCount == 0)
            return true;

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

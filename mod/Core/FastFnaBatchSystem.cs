#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Eliminates verified FNA/TileBatch CPU &amp; GC overhead with 100% visual parity (Pillar 2):
/// 1. SpriteBatch.FlushBatch ILHook: in FNA, FlushBatch() calls PrepRenderState() (4 GPU state binds,
///    SetVertexBuffer, Indices, 16 matrix float writes, spriteEffectPass.Apply() -&gt; FNA3D_ApplyEffect)
///    BEFORE checking `if (numSprites == 0) return;`.
///    CRITICAL IL INVARIANT: TileBatch.Begin(7) intentionally invokes `this._spriteBatch.Begin(); End();`
///    with 0 sprites on its PRIVATE _spriteBatch to bind vertex buffers and apply spriteEffectPass.
///    Therefore, we ONLY skip empty flushes on `ReferenceEquals(sb, Main.spriteBatch) &amp;&amp; customEffect == null`.
/// 2. TileBatch.DrawBatch / SortedDrawBatch ILHook: replaces `GraphicsDevice.GetVertexBuffers()[0].VertexBuffer`
///    (which allocates `new VertexBufferBinding[N]` + `Array.Copy` every batch) with a zero-alloc direct
///    read of `GraphicsDevice.vertexBufferBindings[0].VertexBuffer`.
/// </summary>
public sealed class FastFnaBatchSystem : ModSystem
{
    private static ILHook? _flushBatchHook;
    private static ILHook? _tileDrawBatchHook;
    private static ILHook? _tileSortedDrawBatchHook;

    private static Func<SpriteBatch, int>? _getNumSprites;
    private static Func<SpriteBatch, Effect?>? _getCustomEffect;
    private static Func<GraphicsDevice, VertexBufferBinding[]?>? _getVertexBufferBindings;

    private static readonly MethodInfo? ShouldSkipEmptyFlushMethod =
        typeof(FastFnaBatchSystem).GetMethod(nameof(ShouldSkipEmptyFlush), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? GetPrimaryVertexBufferMethod =
        typeof(FastFnaBatchSystem).GetMethod(nameof(GetPrimaryVertexBuffer), BindingFlags.Static | BindingFlags.Public);

    internal static bool FlushBatchIlPatched { get; private set; }
    internal static bool TileDrawBatchIlPatched { get; private set; }
    internal static bool TileSortedDrawBatchIlPatched { get; private set; }
    internal static long EmptyBatchSkips { get; private set; }
    internal static long ActiveMainFlushes { get; private set; }
    internal static long ZeroAllocVertexBufferReads { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        FlushBatchIlPatched = false;
        TileDrawBatchIlPatched = false;
        TileSortedDrawBatchIlPatched = false;
        AdamantineConfig.RefreshCachedFlags();

        TryBindReflection();
        TryPatchSpriteBatchFlush();
        TryPatchTileBatchVertexBuffer();

        Mod.Logger.Info(
            $"[Adamantine] FastFnaBatch: flushSkipIL={FlushBatchIlPatched}, " +
            $"tileVbIL={TileDrawBatchIlPatched}/{TileSortedDrawBatchIlPatched}.");
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            _flushBatchHook?.Dispose();
            _flushBatchHook = null;
            _tileDrawBatchHook?.Dispose();
            _tileDrawBatchHook = null;
            _tileSortedDrawBatchHook?.Dispose();
            _tileSortedDrawBatchHook = null;
        }

        _getNumSprites = null;
        _getCustomEffect = null;
        _getVertexBufferBindings = null;
        FlushBatchIlPatched = false;
        TileDrawBatchIlPatched = false;
        TileSortedDrawBatchIlPatched = false;
    }

    internal static void ResetStats()
    {
        EmptyBatchSkips = 0;
        ActiveMainFlushes = 0;
        ZeroAllocVertexBufferReads = 0;
    }

    private static void TryBindReflection()
    {
        const BindingFlags nf = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            FieldInfo? numField = typeof(SpriteBatch).GetField("numSprites", nf);
            FieldInfo? fxField = typeof(SpriteBatch).GetField("customEffect", nf);
            FieldInfo? vbField = typeof(GraphicsDevice).GetField("vertexBufferBindings", nf);

            _getNumSprites = numField is not null && numField.FieldType == typeof(int)
                ? CompileGetter<SpriteBatch, int>(numField)
                : null;
            _getCustomEffect = fxField is not null && fxField.FieldType == typeof(Effect)
                ? CompileGetter<SpriteBatch, Effect?>(fxField)
                : null;
            _getVertexBufferBindings = vbField is not null && vbField.FieldType == typeof(VertexBufferBinding[])
                ? CompileGetter<GraphicsDevice, VertexBufferBinding[]?>(vbField)
                : null;
        }
        catch
        {
            _getNumSprites = null;
            _getCustomEffect = null;
            _getVertexBufferBindings = null;
        }
    }

    private static Func<TTarget, TValue> CompileGetter<TTarget, TValue>(FieldInfo field)
    {
        ParameterExpression p = Expression.Parameter(typeof(TTarget), "t");
        Expression access = Expression.Field(p, field);
        if (access.Type != typeof(TValue))
            access = Expression.Convert(access, typeof(TValue));
        return Expression.Lambda<Func<TTarget, TValue>>(access, p).Compile();
    }

    private void TryPatchSpriteBatchFlush()
    {
        if (_getNumSprites is null || _getCustomEffect is null || ShouldSkipEmptyFlushMethod is null)
            return;

        MethodInfo? flushMethod = typeof(SpriteBatch).GetMethod(
            "FlushBatch",
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            Type.EmptyTypes,
            null);
        if (flushMethod is null)
            return;

        try
        {
            _flushBatchHook = new ILHook(flushMethod, static il => FlushBatchIlPatched = PatchFlushBatchIl(il));
        }
        catch (Exception ex)
        {
            FlushBatchIlPatched = false;
            Mod.Logger.Warn($"[Adamantine] FastFnaBatch: could not patch SpriteBatch.FlushBatch: {ex.Message}");
        }
    }

    private void TryPatchTileBatchVertexBuffer()
    {
        if (_getVertexBufferBindings is null || GetPrimaryVertexBufferMethod is null)
            return;

        const BindingFlags nf = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo? drawBatch = typeof(TileBatch).GetMethod("DrawBatch", nf, null, Type.EmptyTypes, null);
        if (drawBatch is not null)
        {
            try
            {
                _tileDrawBatchHook = new ILHook(drawBatch, static il => TileDrawBatchIlPatched = PatchTileBatchVertexBufferIl(il));
            }
            catch (Exception ex)
            {
                TileDrawBatchIlPatched = false;
                Mod.Logger.Warn($"[Adamantine] FastFnaBatch: could not patch TileBatch.DrawBatch: {ex.Message}");
            }
        }

        MethodInfo? sortedDrawBatch = typeof(TileBatch).GetMethod("SortedDrawBatch", nf, null, Type.EmptyTypes, null);
        if (sortedDrawBatch is not null)
        {
            try
            {
                _tileSortedDrawBatchHook = new ILHook(sortedDrawBatch, static il => TileSortedDrawBatchIlPatched = PatchTileBatchVertexBufferIl(il));
            }
            catch (Exception ex)
            {
                TileSortedDrawBatchIlPatched = false;
                Mod.Logger.Warn($"[Adamantine] FastFnaBatch: could not patch TileBatch.SortedDrawBatch: {ex.Message}");
            }
        }
    }

    internal static bool PatchFlushBatchIl(ILContext il)
    {
        if (ShouldSkipEmptyFlushMethod is null)
            return false;

        var ins = il.Body.Instructions;
        if (ins.Count < 6)
            return false;

        // Verify exact FNA layout:
        // IL_0000: ldarg.0
        // IL_0001: call SpriteBatch::PrepRenderState()
        // IL_0006: ldarg.0
        // IL_0007: ldfld int SpriteBatch::numSprites
        if (ins[0].OpCode != OpCodes.Ldarg_0 ||
            ins[1].OpCode != OpCodes.Call ||
            ins[1].Operand is not MethodReference mr ||
            mr.Name != "PrepRenderState")
        {
            return false;
        }

        var c = new ILCursor(il);
        Instruction origStart = ins[0];
        c.Goto(origStart, MoveType.Before);
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Call, il.Import(ShouldSkipEmptyFlushMethod));
        c.Emit(OpCodes.Brfalse_S, origStart);
        c.Emit(OpCodes.Ret);
        return true;
    }

    internal static bool PatchTileBatchVertexBufferIl(ILContext il)
    {
        if (GetPrimaryVertexBufferMethod is null)
            return false;

        var ins = il.Body.Instructions;
        MethodReference? imported = null;

        // Match exact sequence (in-place nop replacement preserves all branch targets):
        //   callvirt VertexBufferBinding[] GraphicsDevice::GetVertexBuffers()
        //   ldc.i4.0
        //   ldelema VertexBufferBinding
        //   call VertexBuffer VertexBufferBinding::get_VertexBuffer()
        for (int i = 0; i + 3 < ins.Count; i++)
        {
            if ((ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call) &&
                ins[i].Operand is MethodReference getVbMr &&
                getVbMr.Name == "GetVertexBuffers" &&
                getVbMr.DeclaringType?.Name == "GraphicsDevice" &&
                ins[i + 1].OpCode == OpCodes.Ldc_I4_0 &&
                ins[i + 2].OpCode == OpCodes.Ldelema &&
                (ins[i + 3].OpCode == OpCodes.Call || ins[i + 3].OpCode == OpCodes.Callvirt) &&
                ins[i + 3].Operand is MethodReference propMr &&
                propMr.Name == "get_VertexBuffer")
            {
                imported ??= il.Import(GetPrimaryVertexBufferMethod);
                ins[i].OpCode = OpCodes.Call;
                ins[i].Operand = imported;
                ins[i + 1].OpCode = OpCodes.Nop;
                ins[i + 1].Operand = null;
                ins[i + 2].OpCode = OpCodes.Nop;
                ins[i + 2].Operand = null;
                ins[i + 3].OpCode = OpCodes.Nop;
                ins[i + 3].Operand = null;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Pure helper deciding whether an empty SpriteBatch.FlushBatch can safely skip PrepRenderState().
    /// Unit-tested in HeadlessTestSuite.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanSkipEmptyFlush(bool featureEnabled, bool isMainSpriteBatch, int numSprites, bool hasCustomEffect) =>
        featureEnabled && isMainSpriteBatch && numSprites == 0 && !hasCustomEffect;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipEmptyFlush(SpriteBatch sb)
    {
        if (!AdamantineConfig.FastFnaBatchEnabled || !ReferenceEquals(sb, Main.spriteBatch))
            return false;

        var getNum = _getNumSprites;
        var getFx = _getCustomEffect;
        if (getNum is null || getFx is null)
            return false;

        int count = getNum(sb);
        if (CanSkipEmptyFlush(true, true, count, getFx(sb) is not null))
        {
            EmptyBatchSkips++;
            return true;
        }

        ActiveMainFlushes++;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static VertexBuffer GetPrimaryVertexBuffer(GraphicsDevice gd)
    {
        if (AdamantineConfig.FastFnaBatchEnabled)
        {
            var getter = _getVertexBufferBindings;
            if (getter is not null)
            {
                VertexBufferBinding[]? bindings = getter(gd);
                if (bindings is not null && bindings.Length > 0)
                {
                    ZeroAllocVertexBufferReads++;
                    return bindings[0].VertexBuffer;
                }
            }
        }

        return gd.GetVertexBuffers()[0].VertexBuffer;
    }
}

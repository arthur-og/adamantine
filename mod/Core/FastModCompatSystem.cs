#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Adamantine.Config;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Targeted, zero-behavior-change compatibility accelerators for verified hotspots found by
/// 27-mod Speedscope profiling:
/// 1. CalValEX.AprilFools.CalPaintOverride.get_TexturesActive(): calls DateTime.Now up to 5x per
///    active NPC per tick inside FindFrame (62% of NPC.UpdateNPC_Inner). Cached for 1 second.
/// 2. Terraria.ModLoader.SceneEffectLoader.UpdateSceneEffect(Player): allocates and resizes a fresh
///    List&lt;AtmosWeight&gt; from capacity 0 every tick (14.2% of Player.Update). Replaced via
///    zero-removal in-place ILHook with a [ThreadStatic] pre-sized cleared list.
/// </summary>
public sealed class FastModCompatSystem : ModSystem
{
    private delegate bool OrigBool();
    private delegate bool HookBool(OrigBool orig);

    private static Hook? _calValExTexturesActiveHook;
    private static ILHook? _sceneEffectIlHook;
    private static bool _calValExCachedResult;
    private static long _calValExNextCheckTick;
    private static MethodInfo? _getReusableAtmosListMethod;

    [ThreadStatic]
    private static object? _reusableAtmosList;

    internal static bool CalValExCacheActive => _calValExTexturesActiveHook is not null;
    internal static bool SceneEffectReuseActive => _sceneEffectIlHook is not null;
    internal static long CalValExCacheHits { get; private set; }
    internal static long SceneEffectListReuses { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        CalValExCacheHits = 0;
        SceneEffectListReuses = 0;
        _calValExNextCheckTick = 0;

        TryPatchSceneEffectLoader();
        TryPatchCalValEx();
    }

    public override void Unload()
    {
        _calValExTexturesActiveHook?.Dispose();
        _calValExTexturesActiveHook = null;
        _sceneEffectIlHook?.Dispose();
        _sceneEffectIlHook = null;
        _getReusableAtmosListMethod = null;
        _reusableAtmosList = null;
        _calValExNextCheckTick = 0;
    }

    private static void TryPatchCalValEx()
    {
        try
        {
            if (!ModLoader.TryGetMod("CalValEX", out Mod? calValEx) || calValEx.Code is null)
                return;

            Type? overrideType = calValEx.Code.GetType("CalValEX.AprilFools.CalPaintOverride");
            MethodInfo? getter = overrideType?.GetMethod(
                "get_TexturesActive",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (getter is null || getter.ReturnType != typeof(bool) || getter.GetParameters().Length != 0)
                return;

            _calValExTexturesActiveHook = new Hook(getter, (HookBool)OnCalValExTexturesActive);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: caching CalValEX.CalPaintOverride.TexturesActive (1s TTL, eliminates per-NPC DateTime.Now).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] CalValEX hook skipped: {ex.Message}");
            _calValExTexturesActiveHook?.Dispose();
            _calValExTexturesActiveHook = null;
        }
    }

    private static bool OnCalValExTexturesActive(OrigBool orig)
    {
        if (!AdamantineConfig.MasterEnabled)
            return orig();

        long now = Stopwatch.GetTimestamp();
        if (now < Interlocked.Read(ref _calValExNextCheckTick))
        {
            CalValExCacheHits++;
            return Volatile.Read(ref _calValExCachedResult);
        }

        bool val = orig();
        Volatile.Write(ref _calValExCachedResult, val);
        Interlocked.Exchange(ref _calValExNextCheckTick, now + Stopwatch.Frequency); // 1 second TTL
        return val;
    }

    private static void TryPatchSceneEffectLoader()
    {
        try
        {
            Type? loaderType = typeof(SceneEffectLoader);
            Type? atmosType = loaderType.GetNestedType("AtmosWeight", BindingFlags.NonPublic | BindingFlags.Public);
            if (atmosType is null)
                return;

            Type listType = typeof(System.Collections.Generic.List<>).MakeGenericType(atmosType);
            ConstructorInfo? ctor = listType.GetConstructor(Type.EmptyTypes);
            MethodInfo? updateMethod = loaderType.GetMethod(
                "UpdateSceneEffect",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Player) },
                null);
            if (ctor is null || updateMethod is null)
                return;

            MethodInfo? helper = typeof(FastModCompatSystem)
                .GetMethod(nameof(GetReusableAtmosList), BindingFlags.Static | BindingFlags.NonPublic)
                ?.MakeGenericMethod(atmosType);
            if (helper is null)
                return;

            _getReusableAtmosListMethod = helper;
            _sceneEffectIlHook = new ILHook(updateMethod, OnIlUpdateSceneEffect);
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SceneEffectLoader ILHook skipped: {ex.Message}");
            _sceneEffectIlHook?.Dispose();
            _sceneEffectIlHook = null;
        }
    }

    private static void OnIlUpdateSceneEffect(ILContext il)
    {
        MethodInfo? helper = _getReusableAtmosListMethod;
        if (helper is null)
            return;

        var c = new ILCursor(il);
        if (c.TryGotoNext(
                MoveType.Before,
                ins => ins.OpCode == OpCodes.Newobj &&
                       ins.Operand is MethodReference mr &&
                       mr.Name == ".ctor" &&
                       mr.DeclaringType.Name.StartsWith("List`1", StringComparison.Ordinal) &&
                       mr.DeclaringType.FullName.Contains("AtmosWeight")))
        {
            c.Next!.OpCode = OpCodes.Call;
            c.Next!.Operand = il.Import(helper);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static System.Collections.Generic.List<T> GetReusableAtmosList<T>()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new System.Collections.Generic.List<T>();

        if (_reusableAtmosList is System.Collections.Generic.List<T> existing)
        {
            existing.Clear();
            SceneEffectListReuses++;
            return existing;
        }

        var created = new System.Collections.Generic.List<T>(64);
        _reusableAtmosList = created;
        SceneEffectListReuses++;
        return created;
    }
}

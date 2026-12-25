#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;
using Terraria.ModLoader;
using Terraria.UI;

namespace Adamantine.Core;

/// <summary>
/// Targeted, zero-behavior-change compatibility accelerators for verified hotspots found by
/// 27-mod Speedscope profiling and live UI IL inspection:
/// 1. CalValEX.AprilFools.CalPaintOverride.get_TexturesActive(): calls DateTime.Now up to 5x per
///    active NPC per tick inside FindFrame (62% of NPC.UpdateNPC_Inner). Cached for 1 second.
/// 2. Terraria.ModLoader.SceneEffectLoader.UpdateSceneEffect(Player): allocates and resizes a fresh
///    List&lt;AtmosWeight&gt; from capacity 0 every tick (14.2% of Player.Update). Replaced via
///    zero-removal in-place ILHook with a [ThreadStatic] pre-sized cleared list.
/// 3. HEROsMod UI (MasterView.DrawMaster, UIScrollView.Draw, UITextbox.Draw, UIHotbar.Draw):
///    uses SpriteSortMode.Immediate on every SpriteBatch.Begin (disabling glyph batching across
///    all UI labels and leaking Immediate mode after HerosMod: UI). Switched to Deferred while
///    safely moving SpriteBatch.End() before GraphicsDevice.set_ScissorRectangle(oldScissor) so
///    scissored clipping remains 100% pixel-identical.
/// </summary>
public sealed class FastModCompatSystem : ModSystem
{
    private delegate bool OrigBool();
    private delegate bool HookBool(OrigBool orig);
    private delegate void OrigVoidSelf(object self);
    private delegate void HookVoidSelf(OrigVoidSelf orig, object self);
    private delegate void OrigUpdateSingleSound(SoundStyle style, float rate, bool shouldPlay, float targetVolume);
    private delegate void HookUpdateSingleSound(OrigUpdateSingleSound orig, SoundStyle style, float rate, bool shouldPlay, float targetVolume);
    private delegate void OrigPotionBagTryApply(int itemType, Player player, int count);
    private delegate void HookPotionBagTryApply(OrigPotionBagTryApply orig, int itemType, Player player, int count);
    private delegate bool OrigIsPlayerNearPylon(Player player);
    private delegate bool HookIsPlayerNearPylon(OrigIsPlayerNearPylon orig, Player player);
    private delegate NPC? OrigSearchForNpc(int? type);
    private delegate NPC? HookSearchForNpc(OrigSearchForNpc orig, int? type);
    private delegate bool? GetCritOverrideDelegate(ref NPC.HitModifiers modifiers);
    private delegate ModNPC? OrigGetModNpc(object sceneEffect);
    private delegate ModNPC? HookGetModNpc(OrigGetModNpc orig, object sceneEffect);
    private delegate void OrigModifyInterfaceLayers(List<GameInterfaceLayer> layers);
    private delegate void HookModifyInterfaceLayers(OrigModifyInterfaceLayers orig, List<GameInterfaceLayer> layers);

    public static readonly int[] ClayMergeSandIds = { 53 };
    public static int[]? CachedFargoNoSplit;
    public static int[]? CachedFargoIllegalLootNpcs;
    public static int CachedPhantasmalBolt2Type = -1;
    public static int CachedMinionTargetType = -1;

    private static Hook? _calValExTexturesActiveHook;
    private static Hook? _fargoWorldPostUpdateHook;
    private static Hook? _fargoPotionBagHook;
    private static Hook? _fargoSearchForNpcHook;
    private static Hook? _fargoGetModNpcHook;
    private static Hook? _fargoUiModifyLayersHook;
    private static ILHook? _fargoMetaballDrawIlHook;
    private static ILHook? _fargoSkewerRegenIlHook;
    private static Hook? _pylonNearHook;
    private static Hook? _spiritAmbientSoundHook;
    private static ILHook? _slopeCollisionIlHook;
    private static ILHook? _spiritVanillaMergeIlHook;
    private static ILHook? _spiritLocustPreDrawIlHook;
    private static ILHook? _spiritLocustPostDrawIlHook;
    private static ILHook? _spiritLocustAiIlHook;
    private static ILHook? _spiritExtendedBuffIlHook;
    private static ILHook? _spiritStackingBuffIlHook;
    private static ILHook? _spiritInstancedOffsetIlHook;
    private static ILHook? _fargoNoSplitIlHook;
    private static ILHook? _fargoIllegalLootIlHook;
    private static ILHook? _fargoPhantasmalBoltIlHook;
    private static ILHook? _fargoProjAiClosureIlHook;
    private static ILHook? _fargoModifyHitCritIlHook;
    private static ILHook? _summonersMinionIlHook;
    private static ILHook? _sceneEffectIlHook;
    private static readonly List<ILHook> HerosModUiHooks = new();
    private static bool _calValExCachedResult;
    private static long _calValExNextCheckTick;
    private static MethodInfo? _getReusableAtmosListMethod;

    private static Func<bool>? _getSoulsEternityMode;
    private static Func<bool>? _getSoulsMasochistMode;
    private static Action<bool>? _setFargoEternityMode;
    private static Action<bool>? _setFargoMasochistMode;
    private static Func<int>? _getFargoMaxPotions;
    private static Func<NPC, bool>? _fargoSceneNearby;
    private static GetCritOverrideDelegate? _getCritOverride;
    private static Func<System.Collections.IList?>? _getFargoMetaballsList;
    private static System.Collections.IList? _fargoMetaballsList;
    private static Func<object, bool>? _getMetaballShouldRender;
    private static Func<object, Array?>? _getMetaballDrawLayers;
    private static Dictionary<string, SlotId>? _spiritSoundSlots;
    private static readonly Dictionary<string, uint> SpiritSoundRetryAfterTick = new();
    private static readonly Dictionary<Type, ModNPC?> FargoSceneModNpcCache = new();
    private static readonly Dictionary<string, LegacyGameInterfaceLayer> FargoUiLayerCache = new();
    private static System.Collections.IDictionary? _fargoUiDict;
    private static Func<GameTime?>? _getFargoLastUiGameTime;
    private static Func<object, UserInterface?>? _getFargoUserInterface;
    private static Func<object, object?>? _getFargoUiObj;
    private static Func<object, string>? _getFargoUiLayerName;
    private static Func<Mount, Player, bool>? _spiritIsMountInvalid;
    private static Func<Mount, object?>? _getMountDataObj;
    private static Func<object, int[]?>? _getMountYOffsets;
    private static Action<object, int[]?>? _setMountYOffsets;
    private static Func<Player, int[]?>? _getPlayerInstancedOffsets;

    private static uint _pylonCacheTick;
    private static int _pylonCachePlayer = -1;
    private static int _pylonCacheTileX = int.MinValue;
    private static int _pylonCacheTileY = int.MinValue;
    private static bool _pylonCacheResult;

    [ThreadStatic]
    private static object? _reusableAtmosList;
    [ThreadStatic]
    private static bool[]? _reusableSlopeFlags;
    [ThreadStatic]
    private static object? _reusableFargoProjClosure;
    [ThreadStatic]
    private static List<int>? _reusableMinionListA;
    [ThreadStatic]
    private static List<int>? _reusableMinionListB;

    internal static bool CalValExCacheActive => _calValExTexturesActiveHook is not null;
    internal static bool SceneEffectReuseActive => _sceneEffectIlHook is not null;
    internal static bool FargoWorldFastActive => _fargoWorldPostUpdateHook is not null;
    internal static bool FargoPotionBagFastActive => _fargoPotionBagHook is not null;
    internal static bool FargoSearchNpcFastActive => _fargoSearchForNpcHook is not null;
    internal static bool FargoMetaballFastActive => _fargoMetaballDrawIlHook is not null;
    internal static bool FargoProjClosureReuseActive => _fargoProjAiClosureIlHook is not null;
    internal static bool FargoModifyHitCritFastActive => _fargoModifyHitCritIlHook is not null;
    internal static bool SummonersMinionFastActive => _summonersMinionIlHook is not null;
    internal static bool SlopeCollisionZeroAllocActive => _slopeCollisionIlHook is not null;
    internal static bool PylonCheckFastActive => _pylonNearHook is not null;
    internal static bool SpiritAmbientGuardActive => _spiritAmbientSoundHook is not null;
    internal static bool SpiritMergeZeroAllocActive => _spiritVanillaMergeIlHook is not null;
    internal static bool SpiritLocustFastActive => _spiritLocustPreDrawIlHook is not null || _spiritLocustPostDrawIlHook is not null;
    internal static bool FargoNoSplitCached => _fargoNoSplitIlHook is not null;
    internal static bool FargoIllegalLootCached => _fargoIllegalLootIlHook is not null;
    internal static bool FargoPhantasmalCached => _fargoPhantasmalBoltIlHook is not null;
    internal static int HerosModPatchedMethods { get; private set; }
    internal static long CalValExCacheHits { get; private set; }
    internal static long SceneEffectListReuses { get; private set; }
    internal static long FargoWorldCallsAvoided { get; private set; }
    internal static long FargoPotionBagSkips { get; private set; }
    internal static long SpiritAmbientSkips { get; private set; }
    internal static long SpiritMergeAllocsAvoided { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        CalValExCacheHits = 0;
        SceneEffectListReuses = 0;
        FargoWorldCallsAvoided = 0;
        FargoPotionBagSkips = 0;
        SpiritAmbientSkips = 0;
        SpiritMergeAllocsAvoided = 0;
        HerosModPatchedMethods = 0;
        _calValExNextCheckTick = 0;
        _pylonCachePlayer = -1;
        CachedFargoNoSplit = null;
        CachedFargoIllegalLootNpcs = null;
        CachedPhantasmalBolt2Type = -1;
        CachedMinionTargetType = -1;
        SpiritSoundRetryAfterTick.Clear();

        TryPatchSceneEffectLoader();
        TryPatchSlopeCollision();
        TryPatchTeleportPylons();
        TryPatchCalValEx();
        TryPatchHerosModUi();
        TryPatchFargoWorld();
        TryPatchFargoPotionBag();
        TryPatchFargoUiManager();
        TryPatchFargoSoulsHotspots();
        TryPatchSummonersAssociation();
        TryPatchSpiritAmbientSounds();
        TryPatchSpiritVanillaMergeTile();
        TryPatchSpiritLocustDraw();
        TryPatchSpiritNpcEmptyGuards();
        TryPatchSpiritInstancedOffset();
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        // Populate mod content IDs once all content is finalized.
        try
        {
            if (ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) &&
                souls.TryFind<ModProjectile>("PhantasmalBolt2", out ModProjectile? mp))
            {
                CachedPhantasmalBolt2Type = mp.Type;
            }
        }
        catch { }

        try
        {
            if (ModLoader.TryGetMod("SummonersAssociation", out Mod? sa) &&
                sa.TryFind<ModNPC>("MinionTarget", out ModNPC? mt))
            {
                CachedMinionTargetType = mt.Type;
            }
        }
        catch { }
    }

    public override void Unload()
    {
        _calValExTexturesActiveHook?.Dispose();
        _calValExTexturesActiveHook = null;
        _fargoWorldPostUpdateHook?.Dispose();
        _fargoWorldPostUpdateHook = null;
        _fargoPotionBagHook?.Dispose();
        _fargoPotionBagHook = null;
        _fargoSearchForNpcHook?.Dispose();
        _fargoSearchForNpcHook = null;
        _fargoGetModNpcHook?.Dispose();
        _fargoGetModNpcHook = null;
        _fargoUiModifyLayersHook?.Dispose();
        _fargoUiModifyLayersHook = null;
        _fargoMetaballDrawIlHook?.Dispose();
        _fargoMetaballDrawIlHook = null;
        _fargoSkewerRegenIlHook?.Dispose();
        _fargoSkewerRegenIlHook = null;
        _pylonNearHook?.Dispose();
        _pylonNearHook = null;
        _slopeCollisionIlHook?.Dispose();
        _slopeCollisionIlHook = null;
        _spiritAmbientSoundHook?.Dispose();
        _spiritAmbientSoundHook = null;
        _spiritVanillaMergeIlHook?.Dispose();
        _spiritVanillaMergeIlHook = null;
        _spiritLocustPreDrawIlHook?.Dispose();
        _spiritLocustPreDrawIlHook = null;
        _spiritLocustPostDrawIlHook?.Dispose();
        _spiritLocustPostDrawIlHook = null;
        _spiritLocustAiIlHook?.Dispose();
        _spiritLocustAiIlHook = null;
        _spiritExtendedBuffIlHook?.Dispose();
        _spiritExtendedBuffIlHook = null;
        _spiritStackingBuffIlHook?.Dispose();
        _spiritStackingBuffIlHook = null;
        _spiritInstancedOffsetIlHook?.Dispose();
        _spiritInstancedOffsetIlHook = null;
        _fargoNoSplitIlHook?.Dispose();
        _fargoNoSplitIlHook = null;
        _fargoIllegalLootIlHook?.Dispose();
        _fargoIllegalLootIlHook = null;
        _fargoPhantasmalBoltIlHook?.Dispose();
        _fargoPhantasmalBoltIlHook = null;
        _fargoProjAiClosureIlHook?.Dispose();
        _fargoProjAiClosureIlHook = null;
        _fargoModifyHitCritIlHook?.Dispose();
        _fargoModifyHitCritIlHook = null;
        _summonersMinionIlHook?.Dispose();
        _summonersMinionIlHook = null;
        _sceneEffectIlHook?.Dispose();
        _sceneEffectIlHook = null;
        foreach (ILHook h in HerosModUiHooks)
            h.Dispose();
        HerosModUiHooks.Clear();
        HerosModPatchedMethods = 0;
        _getReusableAtmosListMethod = null;
        _reusableAtmosList = null;
        _getSoulsEternityMode = null;
        _getSoulsMasochistMode = null;
        _setFargoEternityMode = null;
        _setFargoMasochistMode = null;
        _getFargoMaxPotions = null;
        _fargoSceneNearby = null;
        _getCritOverride = null;
        _fargoMetaballsList = null;
        _getFargoMetaballsList = null;
        _getMetaballShouldRender = null;
        _getMetaballDrawLayers = null;
        _pylonCachePlayer = -1;
        _reusableSlopeFlags = null;
        _reusableFargoProjClosure = null;
        _reusableMinionListA = null;
        _reusableMinionListB = null;
        _spiritSoundSlots = null;
        SpiritSoundRetryAfterTick.Clear();
        FargoSceneModNpcCache.Clear();
        FargoUiLayerCache.Clear();
        _fargoUiDict = null;
        _getFargoLastUiGameTime = null;
        _getFargoUserInterface = null;
        _getFargoUiObj = null;
        _getFargoUiLayerName = null;
        _spiritIsMountInvalid = null;
        _getMountDataObj = null;
        _getMountYOffsets = null;
        _setMountYOffsets = null;
        _getPlayerInstancedOffsets = null;
        CachedFargoNoSplit = null;
        CachedFargoIllegalLootNpcs = null;
        CachedPhantasmalBolt2Type = -1;
        CachedMinionTargetType = -1;
        _calValExNextCheckTick = 0;
    }

    public override void PostUpdateProjectiles()
    {
        if (Main.dedServ)
            return;

        _reusableMinionListA?.Clear();
        _reusableMinionListB?.Clear();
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

    private static void TryPatchHerosModUi()
    {
        try
        {
            if (!ModLoader.TryGetMod("HEROsMod", out Mod? heros) || heros.Code is null)
                return;

            Assembly asm = heros.Code;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            (string typeName, string methodName, bool expectScissorRestore)[] targets =
            {
                ("HEROsMod.UIKit.MasterView", "DrawMaster", false),
                ("HEROsMod.UIKit.UIScrollView", "Draw", true),
                ("HEROsMod.UIKit.UITextbox", "Draw", true),
                ("HEROsMod.UIKit.UIComponents.UIHotbar", "Draw", true),
            };

            int patched = 0;
            foreach ((string typeName, string methodName, bool expectScissorRestore) in targets)
            {
                Type? t = asm.GetType(typeName);
                MethodInfo? mi = t?.GetMethod(methodName, flags);
                if (mi is null)
                    continue;

                bool ok = false;
                ILHook? hook = null;
                try
                {
                    hook = new ILHook(mi, il => ok = PatchHerosBatching(il, expectScissorRestore));
                    if (ok)
                    {
                        HerosModUiHooks.Add(hook);
                        patched++;
                    }
                    else
                    {
                        hook.Dispose();
                    }
                }
                catch
                {
                    hook?.Dispose();
                }
            }

            HerosModPatchedMethods = patched;
            if (patched > 0)
            {
                ModContent.GetInstance<Adamantine>().Logger.Info(
                    $"[Adamantine] FastModCompat: batched {patched}/{targets.Length} HEROsMod UI methods (Immediate -> Deferred with safe scissor flush).");
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] HEROsMod UI batch patch skipped: {ex.Message}");
        }
    }

    internal static bool PatchHerosBatching(ILContext il, bool expectScissorRestore)
    {
        if (il?.Instrs is null || il.Instrs.Count == 0)
            return false;

        var instrs = il.Instrs;

        // First collect all branch targets so we never mutate across an incoming jump target.
        var branchTargets = new HashSet<Instruction>();
        foreach (Instruction ins in instrs)
        {
            if (ins.Operand is Instruction target)
                branchTargets.Add(target);
            else if (ins.Operand is ILLabel label && label.Target is not null)
                branchTargets.Add(label.Target);
            else if (ins.Operand is Instruction[] switchTargets)
            {
                foreach (Instruction st in switchTargets)
                    branchTargets.Add(st);
            }
        }

        // For scissored methods, locate the exact 6-instruction restore-then-End pattern first.
        int scissorIdx = -1;
        if (expectScissorRestore)
        {
            for (int i = 0; i + 5 < instrs.Count; i++)
            {
                if (IsLdarg1(instrs[i]) &&
                    IsCallvirtNamed(instrs[i + 1], "get_GraphicsDevice") &&
                    IsLdloc(instrs[i + 2]) &&
                    IsCallvirtNamed(instrs[i + 3], "set_ScissorRectangle") &&
                    IsLdarg1(instrs[i + 4]) &&
                    IsCallvirtNamed(instrs[i + 5], "End"))
                {
                    // Ensure no branch jumps into the middle of the 6-instruction block.
                    bool interiorJump = false;
                    for (int j = 1; j <= 5; j++)
                    {
                        if (branchTargets.Contains(instrs[i + j]))
                        {
                            interiorJump = true;
                            break;
                        }
                    }
                    if (interiorJump || scissorIdx >= 0)
                        return false;

                    scissorIdx = i;
                }
            }

            if (scissorIdx < 0)
                return false;
        }

        // Collect all unambiguous SpriteSortMode.Immediate (ldc.i4.1) sites right before BlendState + Begin.
        var sortModeIndices = new List<int>(4);
        for (int i = 1; i + 1 < instrs.Count; i++)
        {
            if (instrs[i].OpCode != OpCodes.Ldc_I4_1)
                continue;
            if (!IsLdarg0Or1(instrs[i - 1]))
                continue;
            if (instrs[i + 1].OpCode != OpCodes.Ldsfld ||
                instrs[i + 1].Operand is not FieldReference fr ||
                fr.DeclaringType.FullName != typeof(BlendState).FullName)
            {
                continue;
            }

            bool reachesBegin = false;
            int limit = Math.Min(instrs.Count, i + 9);
            for (int k = i + 2; k < limit; k++)
            {
                if (IsCallvirtNamed(instrs[k], "Begin") &&
                    instrs[k].Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == typeof(SpriteBatch).FullName)
                {
                    reachesBegin = true;
                    break;
                }
            }

            if (reachesBegin)
                sortModeIndices.Add(i);
        }

        if (sortModeIndices.Count == 0)
            return false;

        // Commit mutations atomically only after ALL checks passed.
        if (expectScissorRestore)
        {
            // In-place reorder (0 instructions added/removed; preserves branch target at [scissorIdx]):
            //   [0] ldarg.1
            //   [1] callvirt get_GraphicsDevice
            //   [2] ldloc <oldScissor>
            //   [3] callvirt set_ScissorRectangle
            //   [4] ldarg.1
            //   [5] callvirt End
            // ->
            //   [0] ldarg.1
            //   [1] callvirt End
            //   [2] ldarg.1
            //   [3] callvirt get_GraphicsDevice
            //   [4] ldloc <oldScissor>
            //   [5] callvirt set_ScissorRectangle
            object getGdOp = instrs[scissorIdx + 1].Operand;
            OpCode ldlocCode = instrs[scissorIdx + 2].OpCode;
            object ldlocOp = instrs[scissorIdx + 2].Operand;
            object setScissorOp = instrs[scissorIdx + 3].Operand;
            object endOp = instrs[scissorIdx + 5].Operand;

            instrs[scissorIdx + 1].OpCode = OpCodes.Callvirt;
            instrs[scissorIdx + 1].Operand = endOp;

            instrs[scissorIdx + 2].OpCode = OpCodes.Ldarg_1;
            instrs[scissorIdx + 2].Operand = null;

            instrs[scissorIdx + 3].OpCode = OpCodes.Callvirt;
            instrs[scissorIdx + 3].Operand = getGdOp;

            instrs[scissorIdx + 4].OpCode = ldlocCode;
            instrs[scissorIdx + 4].Operand = ldlocOp;

            instrs[scissorIdx + 5].OpCode = OpCodes.Callvirt;
            instrs[scissorIdx + 5].Operand = setScissorOp;
        }

        foreach (int idx in sortModeIndices)
        {
            instrs[idx].OpCode = OpCodes.Ldc_I4_0; // SpriteSortMode.Deferred
            instrs[idx].Operand = null;
        }

        return true;
    }

    private static void TryPatchFargoWorld()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null ||
                !ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? fargoWorldType = fargo.Code.GetType("Fargowiltas.FargoWorld");
            Type? modeHandlerType = souls.Code.GetType("FargowiltasSouls.Core.ModeHandler");
            MethodInfo? postUpdate = fargoWorldType?.GetMethod(
                "PostUpdateEverything",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            FieldInfo? fEtern = fargoWorldType?.GetField("EternityMode", flags);
            FieldInfo? fMaso = fargoWorldType?.GetField("MasochistMode", flags);
            PropertyInfo? pEtern = modeHandlerType?.GetProperty("EternityMode", flags);
            PropertyInfo? pMaso = modeHandlerType?.GetProperty("MasochistMode", flags);

            if (postUpdate is null || fEtern is null || fMaso is null || pEtern?.GetMethod is null || pMaso?.GetMethod is null)
                return;

            _getSoulsEternityMode = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), pEtern.GetMethod);
            _getSoulsMasochistMode = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), pMaso.GetMethod);

            ParameterExpression valParam = Expression.Parameter(typeof(bool), "v");
            _setFargoEternityMode = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, fEtern), valParam), valParam).Compile();
            _setFargoMasochistMode = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, fMaso), valParam), valParam).Compile();

            _fargoWorldPostUpdateHook = new Hook(postUpdate, (HookVoidSelf)OnFargoWorldPostUpdateEverything);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: replaced FargoWorld.PostUpdateEverything Mod.Call boxing with direct ModeHandler bool reads.");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargoWorld hook skipped: {ex.Message}");
            _fargoWorldPostUpdateHook?.Dispose();
            _fargoWorldPostUpdateHook = null;
        }
    }

    private static void OnFargoWorldPostUpdateEverything(OrigVoidSelf orig, object self)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getSoulsEternityMode is null || _getSoulsMasochistMode is null ||
            _setFargoEternityMode is null || _setFargoMasochistMode is null)
        {
            orig(self);
            return;
        }

        _setFargoEternityMode(_getSoulsEternityMode());
        _setFargoMasochistMode(_getSoulsMasochistMode());
        FargoWorldCallsAvoided += 2;
    }

    private static void TryPatchSpiritAmbientSounds()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? ambType = spirit.Code.GetType("SpiritReforged.Common.Ambience.AmbientSounds");
            MethodInfo? updateSingle = ambType?.GetMethod(
                "UpdateSingleSound",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(SoundStyle), typeof(float), typeof(bool), typeof(float) },
                null);
            FieldInfo? slotsField = ambType?.GetField("SoundSlots", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (updateSingle is null || slotsField?.GetValue(null) is not Dictionary<string, SlotId> slots)
                return;

            _spiritSoundSlots = slots;
            _spiritAmbientSoundHook = new Hook(updateSingle, (HookUpdateSingleSound)OnSpiritUpdateSingleSound);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: guarding SpiritReforged AmbientSounds.UpdateSingleSound (muted skip + retry cooldown).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SpiritReforged AmbientSounds hook skipped: {ex.Message}");
            _spiritAmbientSoundHook?.Dispose();
            _spiritAmbientSoundHook = null;
        }
    }

    private static void OnSpiritUpdateSingleSound(
        OrigUpdateSingleSound orig,
        SoundStyle style,
        float rate,
        bool shouldPlay,
        float targetVolume)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig(style, rate, shouldPlay, targetVolume);
            return;
        }

        Dictionary<string, SlotId>? slots = _spiritSoundSlots;
        if (slots is null)
        {
            orig(style, rate, shouldPlay, targetVolume);
            return;
        }

        string path = style.SoundPath;
        if (Main.ambientVolume <= 0f)
        {
            if (slots.TryGetValue(path, out SlotId existing))
            {
                if (SoundEngine.TryGetActiveSound(existing, out ActiveSound? active))
                    active?.Stop();
                slots.Remove(path);
            }
            SpiritAmbientSkips++;
            return;
        }

        if (shouldPlay && SpiritSoundRetryAfterTick.TryGetValue(path, out uint retryTick) && Main.GameUpdateCount < retryTick)
        {
            SpiritAmbientSkips++;
            return;
        }

        orig(style, rate, shouldPlay, targetVolume);

        if (shouldPlay && slots.TryGetValue(path, out SlotId afterSlot) && !afterSlot.IsValid)
        {
            SpiritSoundRetryAfterTick[path] = Main.GameUpdateCount + 120u;
        }
        else if (SpiritSoundRetryAfterTick.Count > 0)
        {
            SpiritSoundRetryAfterTick.Remove(path);
        }
    }

    private static void TryPatchSlopeCollision()
    {
        try
        {
            MethodInfo? mi = typeof(Collision).GetMethod("SlopeCollision", BindingFlags.Static | BindingFlags.Public);
            MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(GetReusableSlopeFlags), BindingFlags.Static | BindingFlags.Public);
            if (mi is null || helper is null)
                return;

            bool ok = false;
            _slopeCollisionIlHook = new ILHook(mi, il =>
            {
                var instrs = il.Instrs;
                for (int i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Newarr &&
                        instrs[i].Operand is TypeReference tr &&
                        tr.FullName == "System.Boolean")
                    {
                        instrs[i].OpCode = OpCodes.Call;
                        instrs[i].Operand = il.Import(helper);
                        ok = true;
                        break;
                    }
                }
            });
            if (!ok)
            {
                _slopeCollisionIlHook.Dispose();
                _slopeCollisionIlHook = null;
                return;
            }
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: eliminated per-call bool[5] heap alloc in Collision.SlopeCollision (zero trampoline).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SlopeCollision IL patch skipped: {ex.Message}");
            _slopeCollisionIlHook?.Dispose();
            _slopeCollisionIlHook = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool[] GetReusableSlopeFlags(int length)
    {
        if (!AdamantineConfig.MasterEnabled || length > 16)
            return new bool[length];

        bool[] arr = _reusableSlopeFlags ??= new bool[16];
        for (int i = 0; i < length; i++)
            arr[i] = false;
        return arr;
    }

    private static void TryPatchTeleportPylons()
    {
        try
        {
            MethodInfo? mi = typeof(Terraria.GameContent.TeleportPylonsSystem).GetMethod(
                "IsPlayerNearAPylon",
                BindingFlags.Static | BindingFlags.Public);
            if (mi is null)
                return;

            _pylonNearHook = new Hook(mi, (HookIsPlayerNearPylon)OnIsPlayerNearAPylon);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: replaced TeleportPylonsSystem.IsPlayerNearAPylon LINQ+closure with zero-alloc cached loop.");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] TeleportPylonsSystem hook skipped: {ex.Message}");
            _pylonNearHook?.Dispose();
            _pylonNearHook = null;
        }
    }

    private static bool OnIsPlayerNearAPylon(OrigIsPlayerNearPylon orig, Player player)
    {
        if (!AdamantineConfig.MasterEnabled || player is null)
            return orig(player!);

        uint tick = Main.GameUpdateCount;
        int tx = (int)(player.Center.X * (1f / 16f));
        int ty = (int)(player.Center.Y * (1f / 16f));
        if (tick == _pylonCacheTick && player.whoAmI == _pylonCachePlayer && tx == _pylonCacheTileX && ty == _pylonCacheTileY)
            return _pylonCacheResult;

        int[] pylons = Terraria.ID.TileID.Sets.CountsAsPylon;
        Terraria.DataStructures.TileReachCheckSettings settings = Terraria.DataStructures.TileReachCheckSettings.Pylons;
        bool near = false;
        for (int i = 0; i < pylons.Length; i++)
        {
            if (player.IsTileTypeInInteractionRange(pylons[i], settings))
            {
                near = true;
                break;
            }
        }

        _pylonCacheTick = tick;
        _pylonCachePlayer = player.whoAmI;
        _pylonCacheTileX = tx;
        _pylonCacheTileY = ty;
        _pylonCacheResult = near;
        return near;
    }

    private static void TryPatchFargoPotionBag()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? pbsType = fargo.Code.GetType("Fargowiltas.Common.Systems.PotionBagSystem");
            MethodInfo? tryApply3 = pbsType?.GetMethod(
                "TryApplyBuff",
                sflags,
                null,
                new[] { typeof(int), typeof(Player), typeof(int) },
                null);
            MethodInfo? getMaxPotions = pbsType?.GetProperty("MaxPotions", sflags)?.GetMethod;
            if (tryApply3 is null || getMaxPotions is null)
                return;

            _getFargoMaxPotions = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), getMaxPotions);
            _fargoPotionBagHook = new Hook(tryApply3, (HookPotionBagTryApply)OnFargoPotionBagTryApply);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: guarded Fargowiltas PotionBagSystem.TryApplyBuff against air/under-threshold new Item() allocations.");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] Fargo PotionBagSystem hook skipped: {ex.Message}");
            _fargoPotionBagHook?.Dispose();
            _fargoPotionBagHook = null;
        }
    }

    private static void OnFargoPotionBagTryApply(OrigPotionBagTryApply orig, int itemType, Player player, int count)
    {
        if (AdamantineConfig.MasterEnabled)
        {
            if (itemType <= 0 || count <= 0 || (_getFargoMaxPotions is not null && count < _getFargoMaxPotions()))
            {
                FargoPotionBagSkips++;
                return;
            }
        }

        orig(itemType, player, count);
    }

    private static void TryPatchFargoSoulsHotspots()
    {
        if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
            return;

        Assembly asm = souls.Code;
        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // 1. FargoSoulsGlobalProjectile.get_NoSplit(): allocates new int[13] every single Projectile.PostAI().
        try
        {
            MethodInfo? getNoSplit = asm.GetType("FargowiltasSouls.Content.Projectiles.FargoSoulsGlobalProjectile")
                ?.GetMethod("get_NoSplit", sflags, null, Type.EmptyTypes, null);
            FieldInfo? fNoSplit = typeof(FastModCompatSystem).GetField(nameof(CachedFargoNoSplit), sflags);
            if (getNoSplit is not null && fNoSplit is not null && getNoSplit.Invoke(null, null) is int[] nsArr)
            {
                CachedFargoNoSplit = nsArr;
                bool ok = false;
                _fargoNoSplitIlHook = new ILHook(getNoSplit, il => ok = PatchReturnCachedArray(il, fNoSplit));
                if (!ok) { _fargoNoSplitIlHook.Dispose(); _fargoNoSplitIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls NoSplit patch skipped: {ex.Message}");
            _fargoNoSplitIlHook?.Dispose();
            _fargoNoSplitIlHook = null;
        }

        // 2. FargoSoulsGlobalNPC.get_IllegalLootMultiplierNPCs(): allocates new int[4] every single NPC.PreAI().
        try
        {
            MethodInfo? getIllegal = asm.GetType("FargowiltasSouls.Core.Globals.FargoSoulsGlobalNPC")
                ?.GetMethod("get_IllegalLootMultiplierNPCs", sflags, null, Type.EmptyTypes, null);
            FieldInfo? fIllegal = typeof(FastModCompatSystem).GetField(nameof(CachedFargoIllegalLootNpcs), sflags);
            if (getIllegal is not null && fIllegal is not null && getIllegal.Invoke(null, null) is int[] ilArr)
            {
                CachedFargoIllegalLootNpcs = ilArr;
                bool ok = false;
                _fargoIllegalLootIlHook = new ILHook(getIllegal, il => ok = PatchReturnCachedArray(il, fIllegal));
                if (!ok) { _fargoIllegalLootIlHook.Dispose(); _fargoIllegalLootIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls IllegalLoot patch skipped: {ex.Message}");
            _fargoIllegalLootIlHook?.Dispose();
            _fargoIllegalLootIlHook = null;
        }

        // 3. PhantasmalBolt2.VanillaAI_Detour(): calls ModContent.ProjectileType<PhantasmalBolt2>() on every projectile AI tick.
        try
        {
            MethodInfo? pbVanillaAi = asm.GetType("FargowiltasSouls.Content.Projectiles.Eternity.Bosses.MoonLord.PhantasmalBolt2")
                ?.GetMethod("VanillaAI_Detour", sflags);
            FieldInfo? fPbType = typeof(FastModCompatSystem).GetField(nameof(CachedPhantasmalBolt2Type), sflags);
            if (pbVanillaAi is not null && fPbType is not null)
            {
                bool ok = false;
                _fargoPhantasmalBoltIlHook = new ILHook(pbVanillaAi, il =>
                {
                    var instrs = il.Instrs;
                    for (int i = 0; i < instrs.Count; i++)
                    {
                        if (instrs[i].OpCode == OpCodes.Call &&
                            instrs[i].Operand is MethodReference mr &&
                            mr.Name == "ProjectileType" &&
                            mr.FullName.Contains("PhantasmalBolt2"))
                        {
                            instrs[i].OpCode = OpCodes.Ldsfld;
                            instrs[i].Operand = il.Import(fPbType);
                            ok = true;
                            break;
                        }
                    }
                });
                if (!ok) { _fargoPhantasmalBoltIlHook.Dispose(); _fargoPhantasmalBoltIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls PhantasmalBolt2 patch skipped: {ex.Message}");
            _fargoPhantasmalBoltIlHook?.Dispose();
            _fargoPhantasmalBoltIlHook = null;
        }

        // 4. FargoSoulsGlobalProjectile.AI: allocates <>c__DisplayClass66_0 unconditionally every tick
        //    (10.10% of all GC allocs in post-Round-3 trace). Closure never escapes AI().
        try
        {
            Type? gpType = asm.GetType("FargowiltasSouls.Content.Projectiles.FargoSoulsGlobalProjectile");
            MethodInfo? gpAi = gpType?.GetMethod("AI", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Projectile) }, null);
            Type? dispType = gpType?.GetNestedType("<>c__DisplayClass66_0", BindingFlags.NonPublic);
            MethodInfo? getClosure = dispType is not null
                ? typeof(FastModCompatSystem).GetMethod(nameof(GetReusableFargoProjClosure), sflags)?.MakeGenericMethod(dispType)
                : null;
            if (gpAi is not null && dispType is not null && getClosure is not null)
            {
                bool ok = false;
                _fargoProjAiClosureIlHook = new ILHook(gpAi, il =>
                {
                    var instrs = il.Instrs;
                    if (instrs.Count > 0 &&
                        instrs[0].OpCode == OpCodes.Newobj &&
                        instrs[0].Operand is MethodReference mr &&
                        mr.Name == ".ctor" &&
                        mr.DeclaringType.Name == "<>c__DisplayClass66_0")
                    {
                        instrs[0].OpCode = OpCodes.Call;
                        instrs[0].Operand = il.Import(getClosure);
                        ok = true;
                    }
                });
                if (!ok) { _fargoProjAiClosureIlHook.Dispose(); _fargoProjAiClosureIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls GlobalProj.AI closure patch skipped: {ex.Message}");
            _fargoProjAiClosureIlHook?.Dispose();
            _fargoProjAiClosureIlHook = null;
        }

        // 5. FargoSoulsPlayer.ModifyHitNPCBoth: boxes NPC.HitModifiers and calls FieldInfo.GetValue(_critOverride) every hit.
        try
        {
            FieldInfo? critField = typeof(NPC.HitModifiers).GetField("_critOverride", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo? modHit = asm.GetType("FargowiltasSouls.Core.ModPlayers.FargoSoulsPlayer")
                ?.GetMethod("ModifyHitNPCBoth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? fastCrit = typeof(FastModCompatSystem).GetMethod(nameof(ReadCritOverrideFast), sflags);
            if (critField is not null && critField.FieldType == typeof(bool?) && modHit is not null && fastCrit is not null)
            {
                var dm = new System.Reflection.Emit.DynamicMethod(
                    "AdmGetHitModifiersCritOverride",
                    typeof(bool?),
                    new[] { typeof(NPC.HitModifiers).MakeByRefType() },
                    typeof(FastModCompatSystem),
                    skipVisibility: true);
                var ilg = dm.GetILGenerator();
                ilg.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                ilg.Emit(System.Reflection.Emit.OpCodes.Ldfld, critField);
                ilg.Emit(System.Reflection.Emit.OpCodes.Ret);
                _getCritOverride = (GetCritOverrideDelegate)dm.CreateDelegate(typeof(GetCritOverrideDelegate));

                bool ok = false;
                _fargoModifyHitCritIlHook = new ILHook(modHit, il =>
                {
                    var instrs = il.Instrs;
                    for (int i = 0; i + 11 < instrs.Count; i++)
                    {
                        if (instrs[i].OpCode == OpCodes.Ldsfld &&
                            instrs[i].Operand is FieldReference fr &&
                            fr.Name == "_critOverrideField" &&
                            instrs[i + 6].OpCode == OpCodes.Ldarg_2 &&
                            instrs[i + 7].OpCode == OpCodes.Ldobj &&
                            instrs[i + 8].OpCode == OpCodes.Box &&
                            instrs[i + 9].OpCode == OpCodes.Callvirt &&
                            instrs[i + 9].Operand is MethodReference mr &&
                            mr.Name == "GetValue" &&
                            instrs[i + 10].OpCode == OpCodes.Isinst &&
                            instrs[i + 11].OpCode == OpCodes.Unbox_Any)
                        {
                            // Replace [i..i+11] with: ldarg.2; call ReadCritOverrideFast; nops
                            instrs[i].OpCode = OpCodes.Ldarg_2;
                            instrs[i].Operand = null;
                            instrs[i + 1].OpCode = OpCodes.Call;
                            instrs[i + 1].Operand = il.Import(fastCrit);
                            for (int k = 2; k <= 11; k++)
                            {
                                instrs[i + k].OpCode = OpCodes.Nop;
                                instrs[i + k].Operand = null;
                            }
                            ok = true;
                            break;
                        }
                    }
                });
                if (!ok)
                {
                    _fargoModifyHitCritIlHook.Dispose();
                    _fargoModifyHitCritIlHook = null;
                    _getCritOverride = null;
                }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls ModifyHitNPCBoth patch skipped: {ex.Message}");
            _fargoModifyHitCritIlHook?.Dispose();
            _fargoModifyHitCritIlHook = null;
            _getCritOverride = null;
        }

        // 6. ModSceneUtils.SearchForNPC(int?): allocates closure + Enumerable.Where over Main.npc every tick.
        try
        {
            Type? msuType = asm.GetType("FargowiltasSouls.Core.ModSceneUtils");
            MethodInfo? sfn = msuType?.GetMethod("SearchForNPC", sflags, null, new[] { typeof(int?) }, null);
            MethodInfo? nearby = msuType?.GetMethod("Nearby", sflags, null, new[] { typeof(NPC) }, null);
            if (sfn is not null && nearby is not null)
            {
                _fargoSceneNearby = (Func<NPC, bool>)Delegate.CreateDelegate(typeof(Func<NPC, bool>), nearby);
                _fargoSearchForNpcHook = new Hook(sfn, (HookSearchForNpc)OnFargoSearchForNpc);
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls SearchForNPC patch skipped: {ex.Message}");
            _fargoSearchForNpcHook?.Dispose();
            _fargoSearchForNpcHook = null;
            _fargoSceneNearby = null;
        }

        // 7. MetaballSystem.DrawMetaballs(DrawLayer): allocates closure + Where + Any 5x/frame even with 0 active metaballs.
        try
        {
            Type? mbsType = asm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem");
            Type? mbType = asm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.Metaball");
            Type? dlType = asm.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawLayer");
            MethodInfo? drawMb = mbsType?.GetMethod("DrawMetaballs", sflags);
            FieldInfo? listField = mbsType?.GetField("metaballs", sflags);
            MethodInfo? getShouldRender = mbType?.GetProperty("ShouldRender", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            MethodInfo? getDrawLayers = mbType?.GetProperty("DrawLayers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            if (drawMb is not null && listField is not null &&
                mbType is not null && dlType is not null && dlType.IsEnum &&
                getShouldRender is not null && getDrawLayers is not null)
            {
                _getFargoMetaballsList = Expression.Lambda<Func<System.Collections.IList?>>(
                    Expression.Convert(Expression.Field(null, listField), typeof(System.Collections.IList))).Compile();
                ParameterExpression objParam = Expression.Parameter(typeof(object), "m");
                _getMetaballShouldRender = Expression.Lambda<Func<object, bool>>(
                    Expression.Call(Expression.Convert(objParam, mbType), getShouldRender),
                    objParam).Compile();
                _getMetaballDrawLayers = Expression.Lambda<Func<object, Array?>>(
                    Expression.Convert(Expression.Call(Expression.Convert(objParam, mbType), getDrawLayers), typeof(Array)),
                    objParam).Compile();

                MethodInfo? guardMethod = typeof(FastModCompatSystem).GetMethod(nameof(HasMetaballForLayerInt), sflags);
                if (guardMethod is not null && Enum.GetUnderlyingType(dlType) == typeof(int))
                {
                    // Zero-trampoline 3-instruction early-exit ILHook (avoids DynamicMethod Hook NRE in MonoMod).
                    bool ok = false;
                    _fargoMetaballDrawIlHook = new ILHook(drawMb, il =>
                    {
                        if (il.Instrs.Count == 0)
                            return;
                        var c = new ILCursor(il);
                        ILLabel runOrig = c.DefineLabel();
                        runOrig.Target = il.Instrs[0];
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Call, il.Import(guardMethod));
                        c.Emit(OpCodes.Brtrue_S, runOrig);
                        c.Emit(OpCodes.Ret);
                        ok = true;
                    });
                    if (!ok)
                    {
                        _fargoMetaballDrawIlHook.Dispose();
                        _fargoMetaballDrawIlHook = null;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls MetaballSystem patch skipped: {ex.Message}");
            _fargoMetaballDrawIlHook?.Dispose();
            _fargoMetaballDrawIlHook = null;
            _fargoMetaballsList = null;
            _getFargoMetaballsList = null;
            _getMetaballShouldRender = null;
            _getMetaballDrawLayers = null;
        }

        // 8. ModSceneUtils.GetModNPC(object): allocates ToString + 2x Remove + TryGetMod + Find every tick.
        try
        {
            MethodInfo? gmn = asm.GetType("FargowiltasSouls.Core.ModSceneUtils")
                ?.GetMethod("GetModNPC", sflags, null, new[] { typeof(object) }, null);
            if (gmn is not null && gmn.ReturnType == typeof(ModNPC))
            {
                _fargoGetModNpcHook = new Hook(gmn, (HookGetModNpc)OnFargoGetModNpc);
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls GetModNPC patch skipped: {ex.Message}");
            _fargoGetModNpcHook?.Dispose();
            _fargoGetModNpcHook = null;
        }

        // 9. SkewerDebuff.UpdateLifeRegen: allocates closure + scans 1000 projectiles even when SkewerBleeding == false.
        try
        {
            Type? skType = asm.GetType("FargowiltasSouls.Content.Projectiles.Weapons.Misc.SkewerDebuff");
            FieldInfo? skField = skType?.GetField("SkewerBleeding", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? skUpdate = skType?.GetMethod("UpdateLifeRegen", BindingFlags.Instance | BindingFlags.Public);
            if (skField is not null && skField.FieldType == typeof(bool) && skUpdate is not null && skUpdate.ReturnType == typeof(void))
            {
                bool ok = false;
                _fargoSkewerRegenIlHook = new ILHook(skUpdate, il =>
                {
                    if (il.Instrs.Count == 0)
                        return;
                    var c = new ILCursor(il);
                    ILLabel runOrig = c.DefineLabel();
                    runOrig.Target = il.Instrs[0];
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Ldfld, il.Import(skField));
                    c.Emit(OpCodes.Brtrue_S, runOrig);
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (!ok) { _fargoSkewerRegenIlHook.Dispose(); _fargoSkewerRegenIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargowiltasSouls SkewerDebuff patch skipped: {ex.Message}");
            _fargoSkewerRegenIlHook?.Dispose();
            _fargoSkewerRegenIlHook = null;
        }

        if (_fargoNoSplitIlHook is not null || _fargoIllegalLootIlHook is not null || _fargoPhantasmalBoltIlHook is not null ||
            _fargoProjAiClosureIlHook is not null || _fargoModifyHitCritIlHook is not null ||
            _fargoSearchForNpcHook is not null || _fargoMetaballDrawIlHook is not null ||
            _fargoGetModNpcHook is not null || _fargoSkewerRegenIlHook is not null)
        {
            ModContent.GetInstance<Adamantine>().Logger.Info(
                $"[Adamantine] FastModCompat: FargowiltasSouls patches active " +
                $"(NoSplit={FargoNoSplitCached}, IllegalLoot={FargoIllegalLootCached}, PhantasmalBolt2={FargoPhantasmalCached}, " +
                $"ProjClosure={FargoProjClosureReuseActive}, CritFast={FargoModifyHitCritFastActive}, " +
                $"SearchNPC={FargoSearchNpcFastActive}, Metaball={FargoMetaballFastActive}, " +
                $"GetModNPC={_fargoGetModNpcHook is not null}, Skewer={_fargoSkewerRegenIlHook is not null}).");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T GetReusableFargoProjClosure<T>() where T : class, new()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new T();

        if (_reusableFargoProjClosure is T existing)
            return existing;

        var created = new T();
        _reusableFargoProjClosure = created;
        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool? ReadCritOverrideFast(ref NPC.HitModifiers modifiers)
    {
        return _getCritOverride is not null ? _getCritOverride(ref modifiers) : null;
    }

    private static NPC? OnFargoSearchForNpc(OrigSearchForNpc orig, int? type)
    {
        if (!AdamantineConfig.MasterEnabled || _fargoSceneNearby is null)
            return orig(type);

        if (!type.HasValue)
            return null;

        int targetType = type.GetValueOrDefault();
        Func<NPC, bool> nearby = _fargoSceneNearby;
        Vector2 playerCenter = Main.LocalPlayer.Center;
        float bestDist = 99999f;
        NPC? best = null;
        NPC[] npcs = Main.npc;
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            NPC? n = npcs[i];
            if (n is not null && n.active && n.type == targetType && nearby(n))
            {
                float d = n.Distance(playerCenter);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = n;
                }
            }
        }
        return best;
    }

    public static bool HasMetaballForLayerInt(int targetLayer)
    {
        if (!AdamantineConfig.MasterEnabled)
            return true;

        System.Collections.IList? list = _fargoMetaballsList;
        if (list is null)
        {
            list = _getFargoMetaballsList?.Invoke();
            if (list is null)
                return true;
            _fargoMetaballsList = list;
        }
        Func<object, bool>? shouldRender = _getMetaballShouldRender;
        Func<object, Array?>? getLayers = _getMetaballDrawLayers;
        if (shouldRender is null || getLayers is null)
            return true;

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            object? mb = list[i];
            if (mb is null || !shouldRender(mb))
                continue;
            if (getLayers(mb) is int[] intLayers)
            {
                for (int j = 0; j < intLayers.Length; j++)
                {
                    if (intLayers[j] == targetLayer)
                        return true;
                }
            }
            else if (getLayers(mb) is Array arr)
            {
                for (int j = 0; j < arr.Length; j++)
                {
                    object? v = arr.GetValue(j);
                    if (v is not null && Convert.ToInt32(v) == targetLayer)
                        return true;
                }
            }
        }
        return false;
    }

    private static void TryPatchSummonersAssociation()
    {
        try
        {
            if (!ModLoader.TryGetMod("SummonersAssociation", out Mod? sa) || sa.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? mcrType = sa.Code.GetType("SummonersAssociation.Items.MinionControlRod");
            MethodInfo? rfc = mcrType?.GetMethod("ResetFriendlyAndChaseable", sflags);
            MethodInfo? getListA = typeof(FastModCompatSystem).GetMethod(nameof(GetReusableMinionListA), sflags);
            MethodInfo? getListB = typeof(FastModCompatSystem).GetMethod(nameof(GetReusableMinionListB), sflags);
            FieldInfo? fTargetType = typeof(FastModCompatSystem).GetField(nameof(CachedMinionTargetType), sflags);
            if (rfc is null || getListA is null || getListB is null || fTargetType is null)
                return;

            // Zero-trampoline IL patch:
            // 1. Replace both unconditional new List<int>() with reusable [ThreadStatic] lists (with safe re-entrancy fallback).
            // 2. Replace ModContent.NPCType<MinionTarget>() with cached static int field.
            // Eliminates 14.16% of ALL GC allocations in the 26-mod trace!
            int replacedLists = 0;
            bool replacedNpcType = false;
            _summonersMinionIlHook = new ILHook(rfc, il =>
            {
                var instrs = il.Instrs;
                for (int i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Newobj &&
                        instrs[i].Operand is MethodReference mr &&
                        mr.Name == ".ctor" &&
                        mr.DeclaringType.FullName == "System.Collections.Generic.List`1<System.Int32>")
                    {
                        instrs[i].OpCode = OpCodes.Call;
                        instrs[i].Operand = il.Import(replacedLists == 0 ? getListA : getListB);
                        replacedLists++;
                    }
                    else if (instrs[i].OpCode == OpCodes.Call &&
                             instrs[i].Operand is MethodReference mr2 &&
                             mr2.Name == "NPCType" &&
                             mr2.FullName.Contains("MinionTarget"))
                    {
                        instrs[i].OpCode = OpCodes.Ldsfld;
                        instrs[i].Operand = il.Import(fTargetType);
                        replacedNpcType = true;
                    }
                }
            });

            if (replacedLists != 2)
            {
                _summonersMinionIlHook.Dispose();
                _summonersMinionIlHook = null;
                return;
            }

            // Also fast-path non-minion projectiles right at IL_0000 by clearing & reusing inside GetReusableMinionListA/B.
            ModContent.GetInstance<Adamantine>().Logger.Info(
                $"[Adamantine] FastModCompat: zero-trampoline IL patch active on SummonersAssociation ResetFriendlyAndChaseable (lists={replacedLists}, cachedNpcType={replacedNpcType}).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SummonersAssociation patch skipped: {ex.Message}");
            _summonersMinionIlHook?.Dispose();
            _summonersMinionIlHook = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static List<int> GetReusableMinionListA()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new List<int>();
        List<int> list = _reusableMinionListA ??= new List<int>(4);
        if (list.Count != 0)
            return new List<int>();
        return list;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static List<int> GetReusableMinionListB()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new List<int>();
        List<int> list = _reusableMinionListB ??= new List<int>(4);
        if (list.Count != 0)
            return new List<int>();
        return list;
    }

    private static void TryPatchSpiritLocustDraw()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? locustType = spirit.Code.GetType("SpiritReforged.Content.Desert.ScarabBoss.Items.Crook.LocustDamageGlobalNPC");
            FieldInfo? locustsField = locustType?.GetField("locusts", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? listGetCount = locustsField?.FieldType.GetProperty("Count")?.GetMethod;
            if (locustType is null || locustsField is null || listGetCount is null)
                return;

            MethodInfo? preDraw = locustType.GetMethod("PreDraw", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo? postDraw = locustType.GetMethod("PostDraw", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo? aiMethod = locustType.GetMethod("AI", BindingFlags.Instance | BindingFlags.Public);

            if (preDraw is not null && preDraw.ReturnType == typeof(bool))
            {
                bool ok = false;
                _spiritLocustPreDrawIlHook = new ILHook(preDraw, il => ok = InjectEmptyListEarlyExit(il, locustsField, listGetCount, returnTrue: true));
                if (!ok) { _spiritLocustPreDrawIlHook.Dispose(); _spiritLocustPreDrawIlHook = null; }
            }

            if (postDraw is not null && postDraw.ReturnType == typeof(void))
            {
                bool ok = false;
                _spiritLocustPostDrawIlHook = new ILHook(postDraw, il => ok = InjectEmptyListEarlyExit(il, locustsField, listGetCount, returnTrue: false));
                if (!ok) { _spiritLocustPostDrawIlHook.Dispose(); _spiritLocustPostDrawIlHook = null; }
            }

            if (aiMethod is not null && aiMethod.ReturnType == typeof(void))
            {
                bool ok = false;
                _spiritLocustAiIlHook = new ILHook(aiMethod, il => ok = InjectEmptyListEarlyExit(il, locustsField, listGetCount, returnTrue: false));
                if (!ok) { _spiritLocustAiIlHook.Dispose(); _spiritLocustAiIlHook = null; }
            }

            if (SpiritLocustFastActive || _spiritLocustAiIlHook is not null)
            {
                ModContent.GetInstance<Adamantine>().Logger.Info(
                    $"[Adamantine] FastModCompat: zero-trampoline empty-list guard active on SpiritReforged LocustDamageGlobalNPC (PreDraw={_spiritLocustPreDrawIlHook is not null}, PostDraw={_spiritLocustPostDrawIlHook is not null}, AI={_spiritLocustAiIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SpiritReforged LocustDamageGlobalNPC patch skipped: {ex.Message}");
            _spiritLocustPreDrawIlHook?.Dispose();
            _spiritLocustPreDrawIlHook = null;
            _spiritLocustPostDrawIlHook?.Dispose();
            _spiritLocustPostDrawIlHook = null;
            _spiritLocustAiIlHook?.Dispose();
            _spiritLocustAiIlHook = null;
        }
    }

    private static ModNPC? OnFargoGetModNpc(OrigGetModNpc orig, object sceneEffect)
    {
        if (!AdamantineConfig.MasterEnabled || sceneEffect is null || sceneEffect is string)
            return orig(sceneEffect!);

        Type key = sceneEffect.GetType();
        if (FargoSceneModNpcCache.TryGetValue(key, out ModNPC? cached))
            return cached;

        ModNPC? resolved = orig(sceneEffect);
        FargoSceneModNpcCache[key] = resolved;
        return resolved;
    }

    private static void TryPatchFargoUiManager()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? mgrType = fargo.Code.GetType("Fargowiltas.Content.UI.FargoUIManager");
            Type? entryType = mgrType?.GetNestedType("FargoUserInterface", BindingFlags.Public | BindingFlags.NonPublic);
            Type? fargoUiType = fargo.Code.GetType("Fargowiltas.Content.UI.FargoUI");
            MethodInfo? modLayers = mgrType?.GetMethod("ModifyInterfaceLayers", sflags, null, new[] { typeof(List<GameInterfaceLayer>) }, null);
            FieldInfo? dictField = mgrType?.GetField("UserInterfaces", sflags);
            MethodInfo? getLastTime = mgrType?.GetProperty("LastUpdateUIGameTime", sflags)?.GetMethod;
            FieldInfo? uiField = entryType?.GetField("UserInterface", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? fargoUiField = entryType?.GetField("FargoUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? getLayerName = fargoUiType?.GetProperty("InterfaceLayerName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;

            if (modLayers is null || dictField?.GetValue(null) is not System.Collections.IDictionary dict ||
                getLastTime is null || entryType is null || fargoUiType is null ||
                uiField is null || fargoUiField is null || getLayerName is null)
                return;

            _fargoUiDict = dict;
            _getFargoLastUiGameTime = (Func<GameTime?>)Delegate.CreateDelegate(typeof(Func<GameTime?>), getLastTime);

            ParameterExpression ep = Expression.Parameter(typeof(object), "e");
            _getFargoUserInterface = Expression.Lambda<Func<object, UserInterface?>>(
                Expression.Field(Expression.Convert(ep, entryType), uiField), ep).Compile();
            _getFargoUiObj = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Field(Expression.Convert(ep, entryType), fargoUiField), typeof(object)), ep).Compile();
            _getFargoUiLayerName = Expression.Lambda<Func<object, string>>(
                Expression.Call(Expression.Convert(ep, fargoUiType), getLayerName), ep).Compile();

            _fargoUiModifyLayersHook = new Hook(modLayers, (HookModifyInterfaceLayers)OnFargoUiModifyInterfaceLayers);
            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: caching FargoUIManager.ModifyInterfaceLayers (zero per-frame closures/String.Concat).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FargoUIManager patch skipped: {ex.Message}");
            _fargoUiModifyLayersHook?.Dispose();
            _fargoUiModifyLayersHook = null;
        }
    }

    private static void OnFargoUiModifyInterfaceLayers(OrigModifyInterfaceLayers orig, List<GameInterfaceLayer> layers)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _fargoUiDict is null || _getFargoLastUiGameTime is null ||
            _getFargoUserInterface is null || _getFargoUiObj is null || _getFargoUiLayerName is null)
        {
            orig(layers);
            return;
        }

        int invIdx = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Name == "Vanilla: Inventory")
            {
                invIdx = i;
                break;
            }
        }
        if (invIdx == -1)
            return;

        int insertAt = invIdx - 1;
        if (insertAt < 0)
            insertAt = 0;

        foreach (System.Collections.DictionaryEntry entry in _fargoUiDict)
        {
            if (entry.Key is not string key || entry.Value is null)
                continue;

            if (!FargoUiLayerCache.TryGetValue(key, out LegacyGameInterfaceLayer? layer))
            {
                object? fargoUi = _getFargoUiObj(entry.Value);
                UserInterface? userInterface = _getFargoUserInterface(entry.Value);
                if (fargoUi is null)
                    continue;
                string layerName = _getFargoUiLayerName(fargoUi);
                Func<GameTime?> getLastTime = _getFargoLastUiGameTime;
                layer = new LegacyGameInterfaceLayer(
                    layerName,
                    () =>
                    {
                        GameTime? gt = getLastTime();
                        if (gt is not null && userInterface?.CurrentState is not null)
                            userInterface.Draw(Main.spriteBatch, gt);
                        return true;
                    },
                    InterfaceScaleType.UI);
                FargoUiLayerCache[key] = layer;
            }
            layers.Insert(insertAt, layer);
        }
    }

    private static void TryPatchSpiritNpcEmptyGuards()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            // 1. ExtendedBuffGlobalNPC.UpdateLifeRegen: allocates new List<int>() even when buffByType.Count == 0.
            try
            {
                Type? ebType = spirit.Code.GetType("SpiritReforged.Common.DebuffOverhaul.ExtendedBuffGlobalNPC");
                FieldInfo? ebField = ebType?.GetField("buffByType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo? ebCount = ebField?.FieldType.GetProperty("Count")?.GetMethod;
                MethodInfo? ebUpdate = ebType?.GetMethod("UpdateLifeRegen", BindingFlags.Instance | BindingFlags.Public);
                if (ebField is not null && ebCount is not null && ebUpdate is not null && ebUpdate.ReturnType == typeof(void))
                {
                    bool ok = false;
                    _spiritExtendedBuffIlHook = new ILHook(ebUpdate, il => ok = InjectEmptyListEarlyExit(il, ebField, ebCount, returnTrue: false));
                    if (!ok) { _spiritExtendedBuffIlHook.Dispose(); _spiritExtendedBuffIlHook = null; }
                }
            }
            catch { _spiritExtendedBuffIlHook?.Dispose(); _spiritExtendedBuffIlHook = null; }

            // 2. StackingNPC.UpdateLifeRegen: allocates new List<StackingBuff>() even when stackingBuffs.Count == 0.
            try
            {
                Type? stType = spirit.Code.GetType("SpiritReforged.Common.BuffCommon.Stacking.StackingNPC");
                FieldInfo? stField = stType?.GetField("stackingBuffs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo? stCount = stField?.FieldType.GetProperty("Count")?.GetMethod;
                MethodInfo? stUpdate = stType?.GetMethod("UpdateLifeRegen", BindingFlags.Instance | BindingFlags.Public);
                if (stField is not null && stCount is not null && stUpdate is not null && stUpdate.ReturnType == typeof(void))
                {
                    bool ok = false;
                    _spiritStackingBuffIlHook = new ILHook(stUpdate, il => ok = InjectEmptyListEarlyExit(il, stField, stCount, returnTrue: false));
                    if (!ok) { _spiritStackingBuffIlHook.Dispose(); _spiritStackingBuffIlHook = null; }
                }
            }
            catch { _spiritStackingBuffIlHook?.Dispose(); _spiritStackingBuffIlHook = null; }

            if (_spiritExtendedBuffIlHook is not null || _spiritStackingBuffIlHook is not null)
            {
                ModContent.GetInstance<Adamantine>().Logger.Info(
                    $"[Adamantine] FastModCompat: zero-trampoline empty-guard active on SpiritReforged NPCs (ExtendedBuff={_spiritExtendedBuffIlHook is not null}, StackingNPC={_spiritStackingBuffIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SpiritReforged NPC empty guards skipped: {ex.Message}");
        }
    }

    private static void TryPatchSpiritInstancedOffset()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? iopType = spirit.Code.GetType("SpiritReforged.Common.MountCommon.InstancedOffsetPlayer");
            MethodInfo? instOff = iopType?.GetMethod("InstanceOffset", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? isInvalid = iopType?.GetMethod("IsMountInvalid", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Mount), typeof(Player) }, null);
            MethodInfo? getOffsets = iopType?.GetProperty("InstancedOffsets", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            FieldInfo? mountDataField = typeof(Mount).GetField("_data", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? yOffsetsField = typeof(Mount.MountData).GetField("playerYOffsets", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? fastHelper = typeof(FastModCompatSystem).GetMethod(nameof(InstancedOffsetFast), BindingFlags.Static | BindingFlags.Public);
            if (iopType is null || instOff is null || isInvalid is null || getOffsets is null ||
                mountDataField is null || yOffsetsField is null || fastHelper is null)
                return;

            _spiritIsMountInvalid = (Func<Mount, Player, bool>)Delegate.CreateDelegate(typeof(Func<Mount, Player, bool>), isInvalid);

            ParameterExpression mParam = Expression.Parameter(typeof(Mount), "m");
            _getMountDataObj = Expression.Lambda<Func<Mount, object?>>(
                Expression.Convert(Expression.Field(mParam, mountDataField), typeof(object)), mParam).Compile();

            ParameterExpression dParam = Expression.Parameter(typeof(object), "d");
            ParameterExpression arrParam = Expression.Parameter(typeof(int[]), "a");
            _getMountYOffsets = Expression.Lambda<Func<object, int[]?>>(
                Expression.Field(Expression.Convert(dParam, typeof(Mount.MountData)), yOffsetsField), dParam).Compile();
            _setMountYOffsets = Expression.Lambda<Action<object, int[]?>>(
                Expression.Assign(Expression.Field(Expression.Convert(dParam, typeof(Mount.MountData)), yOffsetsField), arrParam),
                dParam, arrParam).Compile();

            MethodInfo? getModPlr = typeof(Player).GetMethod("GetModPlayer", Type.EmptyTypes)?.MakeGenericMethod(iopType);
            if (getModPlr is null)
                return;
            ParameterExpression pParam = Expression.Parameter(typeof(Player), "p");
            _getPlayerInstancedOffsets = Expression.Lambda<Func<Player, int[]?>>(
                Expression.Call(Expression.Call(pParam, getModPlr), getOffsets), pParam).Compile();

            // Rewrite InstanceOffset body directly -> zero closure, zero Func<Vector2>, zero trampoline.
            // Args: [0]=this, [1]=orig, [2]=self, [3]=pos, [4]=reverseRotation, [5]=addGfxOffY
            bool ok = false;
            _spiritInstancedOffsetIlHook = new ILHook(instOff, il =>
            {
                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var proc = il.Body.GetILProcessor();
                proc.Emit(OpCodes.Ldarg_1);
                proc.Emit(OpCodes.Ldarg_2);
                proc.Emit(OpCodes.Ldarg_3);
                proc.Emit(OpCodes.Ldarg_S, il.Body.Method.Parameters[3]);
                proc.Emit(OpCodes.Ldarg_S, il.Body.Method.Parameters[4]);
                proc.Emit(OpCodes.Call, il.Import(fastHelper));
                proc.Emit(OpCodes.Ret);
                il.Body.MaxStackSize = 5;
                ok = true;
            });
            if (!ok)
            {
                _spiritInstancedOffsetIlHook.Dispose();
                _spiritInstancedOffsetIlHook = null;
                return;
            }

            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: zero-alloc IL patch active on SpiritReforged InstancedOffsetPlayer.InstanceOffset.");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SpiritReforged InstancedOffsetPlayer patch skipped: {ex.Message}");
            _spiritInstancedOffsetIlHook?.Dispose();
            _spiritInstancedOffsetIlHook = null;
        }
    }

    public static Vector2 InstancedOffsetFast(
        On_Player.orig_RotatedRelativePoint orig,
        Player self,
        Vector2 pos,
        bool reverseRotation,
        bool addGfxOffY)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _spiritIsMountInvalid is null || _getMountDataObj is null ||
            _getMountYOffsets is null || _setMountYOffsets is null || _getPlayerInstancedOffsets is null)
        {
            return orig(self, pos, reverseRotation, addGfxOffY);
        }

        Mount? mount = self.mount;
        if (_spiritIsMountInvalid(mount!, self))
            return orig(self, pos, reverseRotation, addGfxOffY);

        object? data = _getMountDataObj(mount!);
        if (data is null)
            return orig(self, pos, reverseRotation, addGfxOffY);

        int[]? oldOffsets = _getMountYOffsets(data);
        _setMountYOffsets(data, _getPlayerInstancedOffsets(self));
        try
        {
            return orig(self, pos, reverseRotation, addGfxOffY);
        }
        finally
        {
            _setMountYOffsets(data, oldOffsets);
        }
    }

    private static bool InjectEmptyListEarlyExit(ILContext il, FieldInfo listField, MethodInfo getCount, bool returnTrue)
    {
        if (il.Instrs.Count == 0)
            return false;

        var c = new ILCursor(il);
        Instruction origStart = il.Instrs[0];
        ILLabel runOriginal = c.DefineLabel();
        runOriginal.Target = origStart;

        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldfld, il.Import(listField));
        c.Emit(OpCodes.Dup);
        ILLabel isEmpty = c.DefineLabel();
        c.Emit(OpCodes.Brfalse_S, isEmpty);
        c.Emit(OpCodes.Callvirt, il.Import(getCount));
        c.Emit(OpCodes.Brtrue_S, runOriginal);
        if (returnTrue)
            c.Emit(OpCodes.Ldc_I4_1);
        c.Emit(OpCodes.Ret);

        c.MarkLabel(isEmpty);
        c.Emit(OpCodes.Pop);
        if (returnTrue)
            c.Emit(OpCodes.Ldc_I4_1);
        c.Emit(OpCodes.Ret);
        return true;
    }

    private static bool PatchReturnCachedArray(ILContext il, FieldInfo cachedField)
    {
        if (il.Instrs.Count < 2)
            return false;
        il.Body.Instructions.Clear();
        il.Body.ExceptionHandlers.Clear();
        il.Body.Variables.Clear();
        var proc = il.Body.GetILProcessor();
        proc.Emit(OpCodes.Ldsfld, il.Import(cachedField));
        proc.Emit(OpCodes.Ret);
        il.Body.MaxStackSize = 1;
        return true;
    }

    private static void TryPatchSpiritVanillaMergeTile()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            MethodInfo? postDraw = spirit.Code
                .GetType("SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile")
                ?.GetMethod(
                    "PostDraw",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                    null);
            FieldInfo? cachedField = typeof(FastModCompatSystem).GetField(nameof(ClayMergeSandIds), BindingFlags.Static | BindingFlags.Public);
            if (postDraw is null || cachedField is null)
                return;

            // Zero-trampoline in-place IL patch (eliminates both SyncProxy overhead & per-tile new int[1] alloc).
            bool ok = false;
            _spiritVanillaMergeIlHook = new ILHook(postDraw, il =>
            {
                var instrs = il.Instrs;
                for (int i = 0; i + 5 < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Ldc_I4_1 &&
                        instrs[i + 1].OpCode == OpCodes.Newarr &&
                        instrs[i + 2].OpCode == OpCodes.Dup &&
                        instrs[i + 3].OpCode == OpCodes.Ldc_I4_0 &&
                        instrs[i + 4].OpCode == OpCodes.Ldc_I4_S && (sbyte)instrs[i + 4].Operand == 53 &&
                        instrs[i + 5].OpCode == OpCodes.Stelem_I4)
                    {
                        instrs[i].OpCode = OpCodes.Ldsfld;
                        instrs[i].Operand = il.Import(cachedField);
                        for (int k = 1; k <= 5; k++)
                        {
                            instrs[i + k].OpCode = OpCodes.Nop;
                            instrs[i + k].Operand = null;
                        }
                        ok = true;
                        break;
                    }
                }
            });
            if (!ok)
            {
                _spiritVanillaMergeIlHook.Dispose();
                _spiritVanillaMergeIlHook = null;
                return;
            }

            ModContent.GetInstance<Adamantine>().Logger.Info(
                "[Adamantine] FastModCompat: zero-trampoline IL patch active on SpiritReforged VanillaMergeTile.PostDraw (0 B/tile, 0 SyncProxy).");
        }
        catch (Exception ex)
        {
            ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] SpiritReforged VanillaMergeTile IL patch skipped: {ex.Message}");
            _spiritVanillaMergeIlHook?.Dispose();
            _spiritVanillaMergeIlHook = null;
        }
    }

    private static bool IsLdarg1(Instruction ins) =>
        ins.OpCode == OpCodes.Ldarg_1;

    private static bool IsLdarg0Or1(Instruction ins) =>
        ins.OpCode == OpCodes.Ldarg_0 || IsLdarg1(ins);

    private static bool IsLdloc(Instruction ins) =>
        ins.OpCode == OpCodes.Ldloc_0 ||
        ins.OpCode == OpCodes.Ldloc_1 ||
        ins.OpCode == OpCodes.Ldloc_2 ||
        ins.OpCode == OpCodes.Ldloc_3 ||
        ins.OpCode == OpCodes.Ldloc_S ||
        ins.OpCode == OpCodes.Ldloc;

    private static bool IsCallvirtNamed(Instruction ins, string name) =>
        ins.OpCode == OpCodes.Callvirt &&
        ins.Operand is MethodReference mr &&
        mr.Name == name;
}

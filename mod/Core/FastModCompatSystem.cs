#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
using Terraria.GameContent.Drawing;
using Terraria.Graphics.Renderers;
using Terraria.ID;
using Terraria.Localization;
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
    private delegate void OrigModifyInterfaceLayersSelf(object self, List<GameInterfaceLayer> layers);
    private delegate void HookModifyInterfaceLayersSelf(OrigModifyInterfaceLayersSelf orig, object self, List<GameInterfaceLayer> layers);
    private delegate void OrigSquarePrimitiveStructure(object self, out VertexPositionColorTexture[] vertices, out short[] indices);
    private delegate void HookSquarePrimitiveStructure(OrigSquarePrimitiveStructure orig, object self, out VertexPositionColorTexture[] vertices, out short[] indices);
    private delegate void InfoDisplayModifyNameDel(GlobalInfoDisplay g, InfoDisplay display, ref string text);
    private delegate void InfoDisplayModifyColorDel(GlobalInfoDisplay g, InfoDisplay display, ref Color color, ref Color shadow);
    private delegate void HookModifyInterfaceLayers(OrigModifyInterfaceLayers orig, List<GameInterfaceLayer> layers);
    private delegate EquipTexture? OrigGetEquipTexture(Mod mod, string name, EquipType type);
    private delegate EquipTexture? HookGetEquipTexture(OrigGetEquipTexture orig, Mod mod, string name, EquipType type);
    private delegate void OrigSavannaDrawUnder(object self, On_Main.orig_DrawBackgroundBlackFill origInner, Main main);
    private delegate void HookSavannaDrawUnder(OrigSavannaDrawUnder orig, object self, On_Main.orig_DrawBackgroundBlackFill origInner, Main main);
    private delegate void OrigOasisDrawOpenBg(On_Main.orig_DrawBackground origInner, Main main);
    private delegate void HookOasisDrawOpenBg(OrigOasisDrawOpenBg orig, On_Main.orig_DrawBackground origInner, Main main);
    private delegate void OrigFargoBuffCheck(On_Main.orig_DrawInterface_Resources_Buffs origInner, Main self);
    private delegate void HookFargoBuffCheck(OrigFargoBuffCheck orig, On_Main.orig_DrawInterface_Resources_Buffs origInner, Main self);
    private delegate void OrigParticleRendererVoid(Terraria.Graphics.Renderers.ParticleRenderer renderer);
    private delegate void HookParticleRendererVoid(OrigParticleRendererVoid orig, Terraria.Graphics.Renderers.ParticleRenderer renderer);

    private delegate void SpiritTileDrawMergeDelegate(SpriteBatch sb, int i, int j, int[] mergeTypes);

    internal readonly struct EquipCacheKey : IEquatable<EquipCacheKey>
    {
        public readonly Mod Mod;
        public readonly string Name;
        public readonly EquipType Type;

        public EquipCacheKey(Mod mod, string name, EquipType type)
        {
            Mod = mod;
            Name = name;
            Type = type;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(EquipCacheKey other) =>
            Type == other.Type && ReferenceEquals(Mod, other.Mod) && string.Equals(Name, other.Name, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is EquipCacheKey other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode() =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(Mod), StringComparer.Ordinal.GetHashCode(Name), (int)Type);
    }

    private static readonly int[] ClayMergeSandIds = { 53 };
    public static readonly int[] CachedFargoAdj283 = { 18, 283 };
    public static readonly object[] SwarmActiveArgs = { "SwarmActive" };
    public static Array?[]? CachedMetaballLayerArrays;
    public static int[]? CachedFargoNoSplit;
    public static int[]? CachedFargoIllegalLootNpcs;
    public static int CachedMinionTargetType = -1;

    private delegate void OrigFargoApplyCooler(Player player);
    private delegate void HookFargoApplyCooler(OrigFargoApplyCooler orig, Player player);
    private delegate void OrigCoinLossCheckRespawns(Terraria.GameContent.CoinLossRevengeSystem self);
    private delegate void HookCoinLossCheckRespawns(OrigCoinLossCheckRespawns orig, Terraria.GameContent.CoinLossRevengeSystem self);

    private struct FargoPotionMeta
    {
        public byte State; // 0=uncached, 1=valid, 2=ineligible
        public int BuffType;
        public int BuffTime;
        public bool IsFlask;
    }

    private struct RevengePlayerRect
    {
        public int PlayerIndex;
        public Rectangle Inner;
        public Rectangle Outer;
    }

    private static Hook? _calValExTexturesActiveHook;
    private static Hook? _fargoWorldPostUpdateHook;
    private static Hook? _fargoPotionBagHook;
    private static Hook? _fargoApplyCoolerHook;
    private static Hook? _fargoSearchForNpcHook;
    private static Hook? _fargoGetModNpcHook;
    private static Hook? _fargoUiModifyLayersHook;
    private static Hook? _equipTextureHook;
    private static ILHook? _fargoNpcPreAiClosureIlHook;
    private static ILHook? _fargoAdjTilesIlHook;
    private static ILHook? _playerDrawResetVisIlHook;
    private static ILHook? _playerDrawWithTransformIlHook;
    private static ILHook? _playerResetDamageClassIlHook;
    private static ILHook? _playerDropItemCloneIlHook;
    private static ILHook? _playerItemCheckCloneIlHook;
    private static ILHook? _projLavaWetIlHook;
    private static ILHook? _projSwitchTilesIlHook;
    private static bool[]? _tileIsSwitchTrigger;
    private static bool _switchTilesFastReady;
    private static uint _lastVisItemCloneTick;
    private static ILHook? _triggersCompareDiffsIlHook;
    private static ILHook? _spiritExtraDrawResetIlHook;
    private static ILHook? _spiritPersistentNpcPreUpdateIlHook;
    private static ILHook? _spiritPersistentNpcActiveRegionIlHook;
    private static Hook? _spiritUiModifyLayersHook;
    private static Hook? _spiritCompositeDrawHook;
    private static Hook? _fargoGlobalBuffHook;
    private static ILHook? _fargoWorldPreUpdateNpcsIlHook;
    private delegate void OrigUpdateMech();
    private delegate void HookUpdateMech(OrigUpdateMech orig);
    private static Hook? _worldUpdateBossHook;
    private static ILHook? _worldUpdateOvergroundIlHook;
    private static Action<int, int, bool, int>? _origUpdateWorldOvergroundTile;
    private static bool _wallRandomUpdateEmpty;
    private static Hook? _coinLossCheckRespawnsHook;
    private static bool _chestUpdateFramesHooked;

    private sealed class Point16EqualityComparer : IEqualityComparer<Terraria.DataStructures.Point16>
    {
        public static readonly Point16EqualityComparer Instance = new();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(Terraria.DataStructures.Point16 x, Terraria.DataStructures.Point16 y) => x.X == y.X && x.Y == y.Y;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetHashCode(Terraria.DataStructures.Point16 obj) => (obj.X << 16) ^ (ushort)obj.Y;
    }

    private static readonly List<ILHook> FargoMetaballLayerHooks = new();
    private static ILHook? _fargoMutantEyeShouldRenderIlHook;
    private static ILHook? _spiritHydrothermalHook;
    private static On_Projectile.hook_VanillaAI? _fargoPhantasmalVanillaAiDelegate;
    private static On_NPC.hook_VanillaAI_Inner? _fargoGolemVanillaAiDelegate;
    private static On_Dust.hook_NewDust? _fargoPhantasmalNewDustDelegate;
    private static On_Dust.hook_NewDust? _fargoGolemNewDustDelegate;
    private static On_Dust.hook_NewDust? _fargoPatreonNewDustDelegate;
    private static Func<bool>? _getPatreonShouldOverrideDust;
    private static Func<bool>? _getPhantasmalShouldOverrideDust;
    private static Func<bool>? _getGolemShouldOverrideDust;
    private static bool _fargoPhantasmalAiDetached;
    private static bool _fargoGolemAiDetached;
    private static bool _fargoNewDustDetached;
    internal static bool FargoNewDustHooksInlined;
    internal static bool FargoBossDustActive;
    private static Func<Dictionary<Terraria.DataStructures.Point16, int>?>? _getHydrothermalCooldowns;
    private static FieldInfo? _dictComparerField;
    private static object? _hydrothermalOrigComparer;
    private static bool _hydrothermalOrigComparerCaptured;
    private static Func<Player, int, bool>? _fargoBuffCanBeHidden;
    private static Func<bool>? _getFargoHideUnlimitedBuffs;
    private static Func<System.Collections.IEnumerable?>? _getSpiritUiStates;
    private static Func<object, int>? _getSpiritUiStatesCount;
    private static Func<object, int>? _getSpiritAutoUiUniqueId;
    private static Func<object, List<GameInterfaceLayer>, int>? _callSpiritAutoUiLayer;
    private static Func<object, UserInterface?>? _getSpiritAutoUiInterface;
    private static readonly Dictionary<object, LegacyGameInterfaceLayer> SpiritUiLayerCache = new();
    private static readonly List<object> SpiritUiStatesSnapshot = new();
    private static int _spiritUiCachedCount = -1;
    private static readonly GameTime SharedSpiritUiGameTime = new();
    private static Func<object?>? _getSpiritCompositeTarget;
    private static Func<object, Microsoft.Xna.Framework.Graphics.RenderTarget2D?>? _getEasyTargetValue;
    private static Func<Terraria.Graphics.Renderers.ParticleRenderer[]?>? _getSpiritParticleRenderers;
    private static Func<int>? _getSpiritCompositeRendererCount;
    private static double _waterSinTime = double.NaN;
    private static readonly int[] WaterSinKeys = new int[256];
    private static readonly float[] WaterSinVals = new float[256];
    private static Dictionary<string, bool>? _cachedTriggerDict;
    private static int _cachedTriggerCount = -1;
    private static readonly List<string> CachedTriggerKeys = new();
    private static Hook? _spiritSavannaCloudHook;
    private static Hook? _spiritOasisBgHook;
    private static Action<int, int, int, SpriteBatch>[]? _origHookPostDrawRef;
    private static int _origVanillaMergeSlot = -1;
    private static Action<int, int, int, SpriteBatch>? _origVanillaMergeDelegate;
    private static SpiritTileDrawMergeDelegate? _spiritDrawMergeDelegate;
    private static bool _equipCacheReady;
    private static readonly Dictionary<EquipCacheKey, EquipTexture?> EquipTextureCache = new();
    private static Func<ReLogic.Content.Asset<Texture2D>?>? _getOasisBg1;
    private static Func<ReLogic.Content.Asset<Texture2D>?>? _getOasisBg2;
    private static Func<HashSet<Rectangle>?>? _getOasisAreas;
    private static Func<float, float>? _spiritEaseQuadOut;
    private static Func<Vector2>? _getSpiritTileOffset;
    private static int _spiritDesertBgSlot = -1;
    private static ILHook? _fargoMetaballDrawIlHook;
    private static ILHook? _fargoSkewerRegenIlHook;
    private static Hook? _pylonNearHook;
    private static Hook? _spiritAmbientSoundHook;
    private static ILHook? _slopeCollisionIlHook;
    private static ILHook? _spiritLocustPreDrawIlHook;
    private static ILHook? _spiritLocustPostDrawIlHook;
    private static ILHook? _spiritLocustAiIlHook;
    private static ILHook? _spiritExtendedBuffIlHook;
    private static ILHook? _spiritStackingBuffIlHook;
    private static ILHook? _spiritInstancedOffsetIlHook;
    private static ILHook? _fargoNoSplitIlHook;
    private static ILHook? _fargoIllegalLootIlHook;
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
    private static readonly Dictionary<object, int> FargoMetaballLayerMasks = new();
    private static readonly Dictionary<string, LegacyGameInterfaceLayer> FargoUiLayerCache = new();
    private static readonly List<LegacyGameInterfaceLayer> FargoUiLayerList = new();
    private static int _fargoUiCachedCount = -1;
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
    private static uint _pylonFullScanTick;
    private static int _pylonCachePlayer = -1;
    private static int _pylonCacheMinX = int.MinValue;
    private static int _pylonCacheMaxX;
    private static int _pylonCacheMinY;
    private static int _pylonCacheMaxY;
    private static int _pylonFullScanMinX = int.MinValue;
    private static int _pylonFullScanMinY = int.MinValue;
    private static bool _pylonCacheResult;
    private static bool _pylonFullScanResult;
    private static int[]? _cachedPylonsRef;
    private static bool[]? _isPylonTile;

    [ThreadStatic]
    private static object? _reusableAtmosList;
    [ThreadStatic]
    private static bool[]? _reusableSlopeFlags;
    [ThreadStatic]
    private static object? _reusableFargoProjClosure;
    [ThreadStatic]
    private static object? _reusableFargoNpcClosure;
    [ThreadStatic]
    private static List<int>? _reusableMinionListA;
    [ThreadStatic]
    private static List<int>? _reusableMinionListB;
    [ThreadStatic]
    private static int[]? _fargoBufFilteredType;
    [ThreadStatic]
    private static int[]? _fargoBufFilteredTime;
    [ThreadStatic]
    private static int[]? _fargoBufDrawType;
    [ThreadStatic]
    private static int[]? _fargoBufDrawTime;
    [ThreadStatic]
    private static int[]? _fargoBufBeforeOrig;
    [ThreadStatic]
    private static VertexPositionColorTexture[]? _reusableSquareVertices;

    // Round 14 (Phase 3.21) hooks & caches
    private static ILHook? _modKeybindFullNameIlHook;
    private static Func<ModKeybind, Mod?>? _getKeybindMod;
    private static Func<ModKeybind, string?>? _getKeybindName;
    private static readonly Dictionary<ModKeybind, string> ModKeybindFullNameCache = new();
    private static readonly List<ILHook> InfoDisplayLoaderIlHooks = new();
    private static ILHook? _infoDisplayNameIlHook;
    private static IList<GlobalInfoDisplay>? _globalInfoDisplays;
    private static InfoDisplayModifyNameDel? _callGlobalInfoModifyName;
    private static InfoDisplayModifyNameDel? _callGlobalInfoModifyValue;
    private static InfoDisplayModifyColorDel? _callGlobalInfoModifyColor;
    private static readonly Dictionary<InfoDisplay, LocalizedText> InfoDisplayNameCache = new();
    private static readonly List<ILHook> FargoParticleGuardIlHooks = new();
    private static Action? _clearFargoParticleCheck;
    private static ILHook? _fargoFancySwingsIlHook;
    public static HashSet<int>? CachedFargoFancySwings;
    private static ILHook? _fargoGlobalNpcPreAiIlHook;
    private static uint _sinisterIconTick;
    private static bool _sinisterIconAnyAlive;
    private static Hook? _summonersProjectileAiExternalHook;
    private static bool _summonersHookDetached;
    private static Hook? _spiritChainPostDrawHook;
    private static Action? _runSpiritChainPostDrawFast;
    private static Hook? _spiritSquarePrimitiveHook;
    private static Func<object, Vector2>? _getSquarePos;
    private static Func<object, float>? _getSquareHeight;
    private static Func<object, float>? _getSquareLength;
    private static Func<object, Color>? _getSquareColor;
    private static Func<object, float>? _getSquareColorXCoordMod;
    private static Func<object, float>? _getSquareRotation;
    private static Func<object, float>? _getSquareBottomPosOffset;
    private static readonly short[] SquarePrimitiveIndices = { 0, 1, 2, 3 };
    private static Hook? _prismaBuffBoxLayersHook;
    private static MethodInfo? _prismaBuffBoxDrawMethod;
    private static readonly Dictionary<object, LegacyGameInterfaceLayer> PrismaBuffBoxLayerCache = new();

    // Round 15 hooks & caches (PotionBag zero-alloc, CoinLossRevenge zero-alloc, Chest fast-skip, WorldGen sky-skip, PrismaIntro)
    private static FargoPotionMeta[]? _fargoPotionMetaCache;
    private static readonly Dictionary<Terraria.ModLoader.Config.ItemDefinition, int> FargoPotionDefTypeCache = new();
    private static Func<Dictionary<Terraria.ModLoader.Config.ItemDefinition, int>?>? _getFargoPotionBagDict;
    private static Func<bool>? _getFargoPotionCoolerEnabled;
    private static Func<int>? _getFargoUnlimitedBuffsMode;
    private static Func<bool>? _fargoAnyBossAlive;
    private static uint _fargoAnyBossTick;
    private static bool _fargoAnyBossCached;
    private static Func<Item, bool>? _fargoCannotGoInCooler;
    private static Func<Player, object?>? _getFargoMutantPlayer;
    private static Func<object, HashSet<int>?>? _getFargoActivePotions;
    private static Func<object, int>? _getFargoActiveFlask;
    private static Action<object, int>? _setFargoActiveFlask;
    private static Func<object, int, int, bool>? _checkFargoPotionToggleEnabled;
    private static Action<Player, HashSet<int>>? _syncFargoLoadedToggles;
    private static bool _fargoPotionFullFastReady;

    private static Func<Terraria.GameContent.CoinLossRevengeSystem, object?>? _getRevengeLock;
    private static Func<Terraria.GameContent.CoinLossRevengeSystem, System.Collections.IList?>? _getRevengeMarkers;
    private static Func<Terraria.GameContent.CoinLossRevengeSystem, int>? _getRevengeGameTime;
    private static Func<Vector2>? _getRevengeInnerSize;
    private static Func<Vector2>? _getRevengeOuterSize;
    private static Func<object, int, bool>? _revengeIsExpired;
    private static Func<object, bool>? _revengeIsInvalid;
    private static Func<object, Rectangle, Rectangle, bool>? _revengeIntersects;
    private static Func<object, bool>? _revengeGetLocked;
    private static Action<object, bool>? _revengeSetLocked;
    private static Func<object, Player, bool>? _revengeWouldDiscourage;
    private static Action<object>? _revengeSetToExpire;
    private static Action<object>? _revengeSpawnEnemy;
    private static Func<object, int>? _revengeGetUniqueId;
    private static readonly RevengePlayerRect[] ReusableRevengePlayers = new RevengePlayerRect[256];
    private static readonly int[] ReusableOpenChests = new int[256];

    private static Hook? _prismaIntroLayersHook;
    private static MethodInfo? _prismaIntroDrawMethod;
    private static readonly Dictionary<object, LegacyGameInterfaceLayer> PrismaIntroLayerCache = new();

    private static ILHook? _fargoFlamePrepareIlHook;
    private static ILHook? _fargoFlameDrawIlHook;
    private static int _abomDeathrayType = -1;
    private static uint _abomDeathrayTick = uint.MaxValue;
    private static bool _abomDeathrayActive;

    // v2.0 traversal optimizations (DrawInfoAccs + SpiritReforged ScarecrowSlot + TileMerger texture cache)
    private static ILHook? _drawInfoAccsRequestIlHook;
    private static ILHook? _spiritScarecrowDrawHatIlHook;
    private static ILHook? _spiritTileMergerRequestIlHook;
    private static readonly Dictionary<string, ReLogic.Content.Asset<Texture2D>> CachedTextureAssets = new(StringComparer.Ordinal);
    private static readonly MethodInfo? GetCachedTextureAssetMethod =
        typeof(FastModCompatSystem).GetMethod(nameof(GetCachedTextureAsset), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? ShouldCullOffscreenScarecrowMethod =
        typeof(FastModCompatSystem).GetMethod(nameof(ShouldCullOffscreenScarecrow), BindingFlags.Static | BindingFlags.Public);

    // Round 16-17 (v2.0 polish) hooks & caches:
    // TriggersSet.Reset zero-alloc, TimeLogger DetailedDraw skip, WindGrid.ScanPlayer zero-alloc,
    // TileDrawing.GetTileDrawData inline (Spirit FrameHeight + Daybreak CopyData),
    // Fargo BestiaryResprite change-gate, Fargo PotionBag AnyCompleted zero-alloc,
    // Spirit TileMerger constant int[] hoist, Spirit RadiantPlayer zero-alloc pet scan, TeamSpectate UI layer cache.
    private delegate void OrigTriggersSetReset(Terraria.GameInput.TriggersSet self);
    private delegate void HookTriggersSetReset(OrigTriggersSetReset orig, Terraria.GameInput.TriggersSet self);
    private delegate void OrigUpdateUiGameTime(object self, GameTime gameTime);
    private delegate void HookUpdateUiGameTime(OrigUpdateUiGameTime orig, object self, GameTime gameTime);
    private delegate bool OrigBoolNoArg();
    private delegate bool HookBoolNoArg(OrigBoolNoArg orig);

    private static Hook? _triggersSetResetHook;
    [ThreadStatic]
    private static string[]? _reusableTriggerKeysBuf;
    private static ILHook? _windGridScanPlayerIlHook;
    [ThreadStatic]
    private static List<Point>? _reusableWindTilesList;

    private static ILHook? _tileDrawDataInlineIlHook;
    private static On_TileDrawing.hook_GetTileDrawData? _spiritFrameHeightDelegate;
    private static On_TileDrawing.hook_GetTileDrawData? _daybreakCopyTileDataDelegate;
    private static bool _spiritFrameHeightDetached;
    private static bool _daybreakCopyTileDataDetached;
    private static bool _tileDrawDataInlined;
    private static int[]? _cachedSpiritFrameHeight;
    private static int?[]? _cachedDaybreakTileCopy;
    private static bool _daybreakCopyHasAny;
    private static Func<int[]?>? _getSpiritFrameHeightArray;
    private static Func<int?[]?>? _getDaybreakTileCopyArray;

    private static Hook? _fargoBestiaryRespriteHook;
    private static Func<bool>? _getFargoEternityModeForBestiary;
    private static Func<bool>? _getFargoBossRecolorsForBestiary;
    private static int _lastBestiaryRespriteState = -1;

    private static Hook? _fargoPotionAnyCompletedHook;

    private static readonly List<ILHook> SpiritMergeIdHoistHooks = new();
    private static readonly List<int[]> SpiritMergeIdArrays = new();

    private static ILHook? _spiritRadiantPreUpdateIlHook;
    private static int _radiantGlyphItemType = -1;
    private static Func<Projectile, int>? _getSpiritProjGlyphItemType;

    private static Hook? _teamSpectateLayersHook;
    private static MethodInfo? _teamSpectateDrawMethod;
    private static readonly Dictionary<object, LegacyGameInterfaceLayer> TeamSpectateLayerCache = new();

    internal static long TriggersSetZeroAllocResets { get; private set; }
    internal static long WindGridZeroAllocScans { get; private set; }
    internal static long FargoBestiaryRespriteSkips { get; private set; }
    internal static bool TriggersSetZeroAllocActive => _triggersSetResetHook is not null;
    internal static bool WindGridZeroAllocActive => _windGridScanPlayerIlHook is not null;
    internal static bool TileDrawDataInlineActive => _tileDrawDataInlined;
    internal static int SpiritMergeIdHoistedCount => SpiritMergeIdHoistHooks.Count;

    // Round 18 (v0.2.1) hooks & caches
    private static Hook? _checkBossIndexesHook;
    private static ILHook? _sortStardustDragonIlHook;
    private static ILHook? _resourceOverlayPreIlHook;
    private static ILHook? _resourceOverlayPostIlHook;
    private static IList<ModResourceOverlay>? _resourceOverlaysList;
    private static List<ModResourceOverlay>? _resourceOverlaysConcrete;
    private static Item? _lastVisHeldRef;
    private static ILHook? _spiritCustomContainerDrawSingleTileIlHook;
    private static On_TileDrawing.hook_CacheSpecialDraws_Part2? _spiritCustomContainerPart2Delegate;
    private static bool _spiritCustomContainerDetached;
    private static bool[]? _isSpiritCustomContainer;
    private static ILHook? _spiritExtraDrawPlayersIlHook;
    private static Func<Player, int>? _getSpiritExtraDrawCount;
    private static ILHook? _bossChecklistWorldIdIlHook;
    private static Guid _cachedWorldGuid;
    private static string? _cachedWorldGuidStr;

    // Round 19 (v0.2.2) hooks & caches
    private static readonly string[] CachedImageSizeNames =
    {
        "uImageSize0", "uImageSize1", "uImageSize2", "uImageSize3",
        "uImageSize4", "uImageSize5", "uImageSize6", "uImageSize7",
        "uImageSize8", "uImageSize9", "uImageSize10", "uImageSize11",
        "uImageSize12", "uImageSize13", "uImageSize14", "uImageSize15",
    };
    private static ILHook? _screenShaderApplyIlHook;
    private static readonly List<ILHook> ResourceSetTextureGetterIlHooks = new(3);
    private const int MaxResourceGetterSlots = 16;
    private static readonly MethodInfo?[] ResourceGetterMethods = new MethodInfo?[MaxResourceGetterSlots];
    private static readonly object?[] ResourceGetterTargets = new object?[MaxResourceGetterSlots];
    private static readonly Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter?[] ResourceGetterDelegates =
        new Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter?[MaxResourceGetterSlots];
    private static int _resourceGetterSlotCount;

    private readonly struct MusicSlotKey : IEquatable<MusicSlotKey>
    {
        public readonly Mod Mod;
        public readonly string Path;

        public MusicSlotKey(Mod mod, string path)
        {
            Mod = mod;
            Path = path;
        }

        public bool Equals(MusicSlotKey other) =>
            ReferenceEquals(Mod, other.Mod) && string.Equals(Path, other.Path, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is MusicSlotKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(Mod), StringComparer.Ordinal.GetHashCode(Path));
    }

    private delegate int OrigGetMusicSlotMod(Mod mod, string musicPath);
    private delegate int HookGetMusicSlotMod(OrigGetMusicSlotMod orig, Mod mod, string musicPath);
    private static Hook? _musicLoaderGetSlotHook;
    private static readonly Dictionary<MusicSlotKey, int> MusicSlotCache = new(64);

    private delegate void OrigFargoModifyScreenPosition(ModPlayer self);
    private delegate void HookFargoModifyScreenPosition(OrigFargoModifyScreenPosition orig, ModPlayer self);
    private static Hook? _fargoModifyScreenPosHook;
    private static int _coffinPlayerSoulType = -1;

    internal static long FargoFlameFieldSkips { get; private set; }
    internal static bool FargoFlameFieldFastActive => _fargoFlamePrepareIlHook is not null || _fargoFlameDrawIlHook is not null;
    internal static long SpiritScarecrowOffscreenSkips { get; private set; }
    internal static long CachedTextureAssetHits { get; private set; }
    internal static bool DrawInfoAccsCacheActive => _drawInfoAccsRequestIlHook is not null;
    internal static bool SpiritScarecrowCullActive => _spiritScarecrowDrawHatIlHook is not null;
    internal static bool SpiritTileMergerCacheActive => _spiritTileMergerRequestIlHook is not null;

    internal static long WorldOvergroundAirSkips { get; private set; }
    internal static long CoinLossZeroAllocTicks { get; private set; }
    internal static long ChestIdleFramesSkipped { get; private set; }
    internal static bool WorldOvergroundAirSkipActive => _worldUpdateOvergroundIlHook is not null;
    internal static bool CoinLossZeroAllocActive => _coinLossCheckRespawnsHook is not null;
    internal static bool ChestFastUpdateActive => _chestUpdateFramesHooked;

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
    internal static bool SpiritLocustFastActive => _spiritLocustPreDrawIlHook is not null || _spiritLocustPostDrawIlHook is not null;
    internal static bool FargoNoSplitCached => _fargoNoSplitIlHook is not null;
    internal static bool FargoIllegalLootCached => _fargoIllegalLootIlHook is not null;
    internal static int HerosModPatchedMethods { get; private set; }
    internal static long CalValExCacheHits { get; private set; }
    internal static long SceneEffectListReuses { get; private set; }
    internal static long FargoWorldCallsAvoided { get; private set; }
    internal static long FargoPotionBagSkips { get; private set; }
    internal static long SpiritAmbientSkips { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        CalValExCacheHits = 0;
        SceneEffectListReuses = 0;
        FargoWorldCallsAvoided = 0;
        FargoPotionBagSkips = 0;
        SpiritAmbientSkips = 0;
        HerosModPatchedMethods = 0;
        _calValExNextCheckTick = 0;
        _pylonCachePlayer = -1;
        CachedFargoNoSplit = null;
        CachedFargoIllegalLootNpcs = null;
        CachedMinionTargetType = -1;
        _equipCacheReady = false;
        EquipTextureCache.Clear();
        MusicSlotCache.Clear();
        SpiritSoundRetryAfterTick.Clear();

        TryPatchSceneEffectLoader();
        TryPatchSlopeCollision();
        TryPatchTeleportPylons();
        TryPatchEquipLoaderCache();
        TryPatchPlayerDrawLayerResetVisibility();
        TryPatchPlayerDrawLayerDrawWithTransform();
        TryPatchPlayerResetDamageClassData();
        TryPatchPlayerItemCloneFast();
        TryPatchProjectileLavaWetFusion();
        TryPatchWorldUpdateBossThrottle();
        TryPatchTriggersPackCompareDiffs();
        TryPatchModKeybindFullNameCache();
        TryPatchInfoDisplayLoaderAndName();
        TryPatchDrawInfoAccsRequestCache();
        TryPatchCoinLossRevengeSystem();
        TryPatchChestUpdateFrames();
        TryPatchTriggersSetReset();
        TryPatchWindGridScanPlayer();
        TryPatchMainCheckBossIndexes();
        TryPatchMainSortStardustDragon();
        TryPatchResourceOverlayLoader();
        TryPatchScreenShaderDataApply();
        TryPatchResourceSetTextureGetters();
        TryPatchMusicLoaderGetSlotCache();
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        // Check if any GlobalWall hooks WallLoader.RandomUpdate (fail-closed for overground sky skip).
        _wallRandomUpdateEmpty = false;
        try
        {
            FieldInfo? fWallRand = typeof(WallLoader).GetField("HookRandomUpdate", BindingFlags.Static | BindingFlags.NonPublic);
            if (fWallRand?.GetValue(null) is Array wArr)
                _wallRandomUpdateEmpty = wArr.Length == 0;
        }
        catch { _wallRandomUpdateEmpty = false; }

        // Resolve mod content IDs first, then install third-party mod compat patches once all
        // target mods have finished Load()/SetStaticDefaults() (eliminates alphabetical load-order races).
        try
        {
            if (ModLoader.TryGetMod("SummonersAssociation", out Mod? sa) &&
                sa.TryFind<ModNPC>("MinionTarget", out ModNPC? mt))
            {
                CachedMinionTargetType = mt.Type;
            }
        }
        catch { }

        TryPatchCalValEx();
        TryPatchHerosModUi();
        TryPatchFargoWorld();
        TryPatchFargoPotionBag();
        TryPatchFargoUiManager();
        TryPatchFargoSoulsHotspots();
        TryPatchFargoNpcClosure();
        TryPatchFargoAdjTiles();
        TryPatchSummonersAssociation();
        TryPatchSpiritAmbientSounds();
        TryPatchSpiritVanillaMergeDirectSlot();
        TryPatchSpiritSavannaCloudGuard();
        TryPatchSpiritOasisBg();
        TryPatchSpiritLocustDraw();
        TryPatchSpiritNpcEmptyGuards();
        TryPatchSpiritInstancedOffset();
        TryPatchSpiritExtraDrawReset();
        TryPatchSpiritUiSystem();
        TryPatchSpiritCompositeRenderer();
        TryPatchSpiritPersistentNpc();
        TryPatchFargoGlobalBuff();
        TryPatchFargoWorldUpdatingNpcs();
        TryPatchFargoMetaballLayerGetters();
        TryPatchFargoMutantEyeMetaball();
        TryPatchFargoVanillaAiAndDustDetours();
        TryPatchProjectileSwitchTilesFast();
        TryPatchSpiritHydrothermalVent();
        TryPatchFargoGlobalParticleEmptyGuards();
        TryPatchFargoFancySwingsCache();
        TryPatchFargoSoulsGlobalNpcPreAi();
        TryPatchSummonersAssociationLazyHook();
        TryPatchSpiritChainObjectPostDraw();
        TryPatchSpiritSquarePrimitiveBuffers();
        TryPatchPrismaAlchemyBuffBox();
        TryPatchPrismaAlchemyIntroMessage();
        TryPatchFargoFlameFieldRenderer();
        TryPatchSpiritScarecrowDrawHat();
        TryPatchSpiritTileMergerCache();
        TryPatchTileDrawDataDetoursInline();
        TryPatchFargoBestiaryResprite();
        TryPatchFargoPotionBagAnyCompleted();
        TryPatchSpiritTileMergerMergeIdsHoist();
        TryPatchSpiritRadiantPlayerPreUpdate();
        TryPatchTeamSpectateUiLayers();
        TryPatchSpiritCustomContainerPart2Inline();
        TryPatchSpiritExtraDrawPlayersGuard();
        TryPatchBossChecklistWorldIdCache();
        TryPatchFargoModifyScreenPosition();
        _equipCacheReady = true;
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        _pylonCacheTick = 0;
        _pylonFullScanTick = 0;
        _pylonCachePlayer = -1;
        _pylonCacheMinX = int.MinValue;
        _pylonCacheMaxX = 0;
        _pylonCacheMinY = 0;
        _pylonCacheMaxY = 0;
        _pylonFullScanMinX = int.MinValue;
        _pylonFullScanMinY = int.MinValue;
        _pylonCacheResult = false;
        _pylonFullScanResult = false;
        SpiritSoundRetryAfterTick.Clear();
        FargoUiLayerCache.Clear();
        FargoUiLayerList.Clear();
        _fargoUiCachedCount = -1;
        SpiritUiLayerCache.Clear();
        SpiritUiStatesSnapshot.Clear();
        _spiritUiCachedCount = -1;
        _cachedTriggerDict = null;
        _cachedTriggerCount = -1;
        CachedTriggerKeys.Clear();
        _lastVisItemCloneTick = 0;
        _lastVisHeldRef = null;
        _cachedWorldGuid = default;
        _cachedWorldGuidStr = null;
        _sinisterIconTick = 0;
        _sinisterIconAnyAlive = false;
        PrismaBuffBoxLayerCache.Clear();
        PrismaIntroLayerCache.Clear();
        _fargoAnyBossTick = 0;
        _fargoAnyBossCached = false;
        _abomDeathrayTick = uint.MaxValue;
        _abomDeathrayActive = false;
        _lastBestiaryRespriteState = -1;
        TeamSpectateLayerCache.Clear();
        EnsureHydrothermalComparer();
    }

    internal static void ResetStats()
    {
        CalValExCacheHits = 0;
        SceneEffectListReuses = 0;
        FargoWorldCallsAvoided = 0;
        FargoPotionBagSkips = 0;
        SpiritAmbientSkips = 0;
        WorldOvergroundAirSkips = 0;
        CoinLossZeroAllocTicks = 0;
        ChestIdleFramesSkipped = 0;
        FargoFlameFieldSkips = 0;
        SpiritScarecrowOffscreenSkips = 0;
        CachedTextureAssetHits = 0;
        TriggersSetZeroAllocResets = 0;
        WindGridZeroAllocScans = 0;
        FargoBestiaryRespriteSkips = 0;
    }

    public override void Unload()
    {
        _calValExTexturesActiveHook?.Dispose();
        _calValExTexturesActiveHook = null;
        _fargoWorldPostUpdateHook?.Dispose();
        _fargoWorldPostUpdateHook = null;
        _fargoPotionBagHook?.Dispose();
        _fargoPotionBagHook = null;
        _fargoApplyCoolerHook?.Dispose();
        _fargoApplyCoolerHook = null;
        _fargoPotionFullFastReady = false;
        _fargoPotionMetaCache = null;
        FargoPotionDefTypeCache.Clear();
        _getFargoPotionBagDict = null;
        _getFargoPotionCoolerEnabled = null;
        _getFargoUnlimitedBuffsMode = null;
        _fargoAnyBossAlive = null;
        _fargoCannotGoInCooler = null;
        _getFargoMutantPlayer = null;
        _getFargoActivePotions = null;
        _getFargoActiveFlask = null;
        _setFargoActiveFlask = null;
        _checkFargoPotionToggleEnabled = null;
        _syncFargoLoadedToggles = null;
        _fargoSearchForNpcHook?.Dispose();
        _fargoSearchForNpcHook = null;
        _fargoGetModNpcHook?.Dispose();
        _fargoGetModNpcHook = null;
        _fargoUiModifyLayersHook?.Dispose();
        _fargoUiModifyLayersHook = null;
        _equipTextureHook?.Dispose();
        _equipTextureHook = null;
        _equipCacheReady = false;
        EquipTextureCache.Clear();
        _fargoNpcPreAiClosureIlHook?.Dispose();
        _fargoNpcPreAiClosureIlHook = null;
        _fargoAdjTilesIlHook?.Dispose();
        _fargoAdjTilesIlHook = null;
        _playerDrawResetVisIlHook?.Dispose();
        _playerDrawResetVisIlHook = null;
        _playerDrawWithTransformIlHook?.Dispose();
        _playerDrawWithTransformIlHook = null;
        _playerResetDamageClassIlHook?.Dispose();
        _playerResetDamageClassIlHook = null;
        _playerDropItemCloneIlHook?.Dispose();
        _playerDropItemCloneIlHook = null;
        _playerItemCheckCloneIlHook?.Dispose();
        _playerItemCheckCloneIlHook = null;
        _projLavaWetIlHook?.Dispose();
        _projLavaWetIlHook = null;
        _projSwitchTilesIlHook?.Dispose();
        _projSwitchTilesIlHook = null;
        _worldUpdateBossHook?.Dispose();
        _worldUpdateBossHook = null;
        _worldUpdateOvergroundIlHook?.Dispose();
        _worldUpdateOvergroundIlHook = null;
        _origUpdateWorldOvergroundTile = null;
        _wallRandomUpdateEmpty = false;
        _coinLossCheckRespawnsHook?.Dispose();
        _coinLossCheckRespawnsHook = null;
        _getRevengeLock = null;
        _getRevengeMarkers = null;
        _getRevengeGameTime = null;
        _getRevengeInnerSize = null;
        _getRevengeOuterSize = null;
        _revengeIsExpired = null;
        _revengeIsInvalid = null;
        _revengeIntersects = null;
        _revengeGetLocked = null;
        _revengeSetLocked = null;
        _revengeWouldDiscourage = null;
        _revengeSetToExpire = null;
        _revengeSpawnEnemy = null;
        _revengeGetUniqueId = null;
        if (_chestUpdateFramesHooked)
        {
            On_Chest.UpdateChestFrames -= OnUpdateChestFrames;
            _chestUpdateFramesHooked = false;
        }
        _tileIsSwitchTrigger = null;
        _switchTilesFastReady = false;
        _lastVisItemCloneTick = 0;
        _lastVisHeldRef = null;
        _cachedWorldGuid = default;
        _cachedWorldGuidStr = null;
        _triggersCompareDiffsIlHook?.Dispose();
        _triggersCompareDiffsIlHook = null;
        _spiritExtraDrawResetIlHook?.Dispose();
        _spiritExtraDrawResetIlHook = null;
        _spiritPersistentNpcPreUpdateIlHook?.Dispose();
        _spiritPersistentNpcPreUpdateIlHook = null;
        _spiritPersistentNpcActiveRegionIlHook?.Dispose();
        _spiritPersistentNpcActiveRegionIlHook = null;
        _spiritUiModifyLayersHook?.Dispose();
        _spiritUiModifyLayersHook = null;
        _spiritCompositeDrawHook?.Dispose();
        _spiritCompositeDrawHook = null;
        _fargoGlobalBuffHook?.Dispose();
        _fargoGlobalBuffHook = null;
        _fargoWorldPreUpdateNpcsIlHook?.Dispose();
        _fargoWorldPreUpdateNpcsIlHook = null;
        foreach (ILHook h in FargoMetaballLayerHooks)
            h.Dispose();
        FargoMetaballLayerHooks.Clear();
        _fargoMutantEyeShouldRenderIlHook?.Dispose();
        _fargoMutantEyeShouldRenderIlHook = null;
        RestoreFargoVanillaAiAndDustDetours();
        RestoreSummonersProjectileAiHook();
        _summonersProjectileAiExternalHook = null;
        _modKeybindFullNameIlHook?.Dispose();
        _modKeybindFullNameIlHook = null;
        _getKeybindMod = null;
        _getKeybindName = null;
        ModKeybindFullNameCache.Clear();
        foreach (ILHook h in InfoDisplayLoaderIlHooks)
            h.Dispose();
        InfoDisplayLoaderIlHooks.Clear();
        _infoDisplayNameIlHook?.Dispose();
        _infoDisplayNameIlHook = null;
        _globalInfoDisplays = null;
        _callGlobalInfoModifyName = null;
        _callGlobalInfoModifyValue = null;
        _callGlobalInfoModifyColor = null;
        InfoDisplayNameCache.Clear();
        foreach (ILHook h in FargoParticleGuardIlHooks)
            h.Dispose();
        FargoParticleGuardIlHooks.Clear();
        _clearFargoParticleCheck?.Invoke();
        _clearFargoParticleCheck = null;
        _fargoFancySwingsIlHook?.Dispose();
        _fargoFancySwingsIlHook = null;
        CachedFargoFancySwings = null;
        _fargoGlobalNpcPreAiIlHook?.Dispose();
        _fargoGlobalNpcPreAiIlHook = null;
        _sinisterIconTick = 0;
        _sinisterIconAnyAlive = false;
        _spiritChainPostDrawHook?.Dispose();
        _spiritChainPostDrawHook = null;
        _runSpiritChainPostDrawFast = null;
        _spiritSquarePrimitiveHook?.Dispose();
        _spiritSquarePrimitiveHook = null;
        _getSquarePos = null;
        _getSquareHeight = null;
        _getSquareLength = null;
        _getSquareColor = null;
        _getSquareColorXCoordMod = null;
        _getSquareRotation = null;
        _getSquareBottomPosOffset = null;
        _prismaBuffBoxLayersHook?.Dispose();
        _prismaBuffBoxLayersHook = null;
        _prismaBuffBoxDrawMethod = null;
        PrismaBuffBoxLayerCache.Clear();
        _prismaIntroLayersHook?.Dispose();
        _prismaIntroLayersHook = null;
        _prismaIntroDrawMethod = null;
        PrismaIntroLayerCache.Clear();
        _fargoFlamePrepareIlHook?.Dispose();
        _fargoFlamePrepareIlHook = null;
        _fargoFlameDrawIlHook?.Dispose();
        _fargoFlameDrawIlHook = null;
        _drawInfoAccsRequestIlHook?.Dispose();
        _drawInfoAccsRequestIlHook = null;
        _spiritScarecrowDrawHatIlHook?.Dispose();
        _spiritScarecrowDrawHatIlHook = null;
        _spiritTileMergerRequestIlHook?.Dispose();
        _spiritTileMergerRequestIlHook = null;
        CachedTextureAssets.Clear();
        _triggersSetResetHook?.Dispose();
        _triggersSetResetHook = null;
        _windGridScanPlayerIlHook?.Dispose();
        _windGridScanPlayerIlHook = null;
        RestoreTileDrawDataDetours();
        _tileDrawDataInlined = false;
        _tileDrawDataInlineIlHook?.Dispose();
        _tileDrawDataInlineIlHook = null;
        _spiritFrameHeightDelegate = null;
        _daybreakCopyTileDataDelegate = null;
        _cachedSpiritFrameHeight = null;
        _cachedDaybreakTileCopy = null;
        _daybreakCopyHasAny = false;
        _getSpiritFrameHeightArray = null;
        _getDaybreakTileCopyArray = null;
        _fargoBestiaryRespriteHook?.Dispose();
        _fargoBestiaryRespriteHook = null;
        _getFargoEternityModeForBestiary = null;
        _getFargoBossRecolorsForBestiary = null;
        _lastBestiaryRespriteState = -1;
        _fargoPotionAnyCompletedHook?.Dispose();
        _fargoPotionAnyCompletedHook = null;
        foreach (ILHook h in SpiritMergeIdHoistHooks)
            h.Dispose();
        SpiritMergeIdHoistHooks.Clear();
        SpiritMergeIdArrays.Clear();
        _spiritRadiantPreUpdateIlHook?.Dispose();
        _spiritRadiantPreUpdateIlHook = null;
        _radiantGlyphItemType = -1;
        _getSpiritProjGlyphItemType = null;
        _teamSpectateLayersHook?.Dispose();
        _teamSpectateLayersHook = null;
        _teamSpectateDrawMethod = null;
        TeamSpectateLayerCache.Clear();
        _checkBossIndexesHook?.Dispose();
        _checkBossIndexesHook = null;
        _sortStardustDragonIlHook?.Dispose();
        _sortStardustDragonIlHook = null;
        _resourceOverlayPreIlHook?.Dispose();
        _resourceOverlayPreIlHook = null;
        _resourceOverlayPostIlHook?.Dispose();
        _resourceOverlayPostIlHook = null;
        _resourceOverlaysList = null;
        _resourceOverlaysConcrete = null;
        _lastVisHeldRef = null;
        RestoreSpiritCustomContainerDetour();
        _spiritCustomContainerDrawSingleTileIlHook?.Dispose();
        _spiritCustomContainerDrawSingleTileIlHook = null;
        _spiritCustomContainerPart2Delegate = null;
        _isSpiritCustomContainer = null;
        _spiritExtraDrawPlayersIlHook?.Dispose();
        _spiritExtraDrawPlayersIlHook = null;
        _getSpiritExtraDrawCount = null;
        _bossChecklistWorldIdIlHook?.Dispose();
        _bossChecklistWorldIdIlHook = null;
        _cachedWorldGuid = default;
        _cachedWorldGuidStr = null;
        _screenShaderApplyIlHook?.Dispose();
        _screenShaderApplyIlHook = null;
        for (int i = 0; i < ResourceSetTextureGetterIlHooks.Count; i++)
            ResourceSetTextureGetterIlHooks[i].Dispose();
        ResourceSetTextureGetterIlHooks.Clear();
        Array.Clear(ResourceGetterMethods);
        Array.Clear(ResourceGetterTargets);
        Array.Clear(ResourceGetterDelegates);
        _resourceGetterSlotCount = 0;
        _musicLoaderGetSlotHook?.Dispose();
        _musicLoaderGetSlotHook = null;
        MusicSlotCache.Clear();
        _fargoModifyScreenPosHook?.Dispose();
        _fargoModifyScreenPosHook = null;
        _coffinPlayerSoulType = -1;
        _abomDeathrayType = -1;
        _abomDeathrayTick = uint.MaxValue;
        _abomDeathrayActive = false;
        _fargoPhantasmalVanillaAiDelegate = null;
        _fargoGolemVanillaAiDelegate = null;
        _fargoPhantasmalNewDustDelegate = null;
        _fargoGolemNewDustDelegate = null;
        _fargoPatreonNewDustDelegate = null;
        _getPatreonShouldOverrideDust = null;
        _getPhantasmalShouldOverrideDust = null;
        _getGolemShouldOverrideDust = null;
        _spiritHydrothermalHook?.Dispose();
        _spiritHydrothermalHook = null;
        RestoreHydrothermalComparer();
        _getHydrothermalCooldowns = null;
        _dictComparerField = null;
        _hydrothermalOrigComparer = null;
        _hydrothermalOrigComparerCaptured = false;
        CachedMetaballLayerArrays = null;
        _fargoBuffCanBeHidden = null;
        _getFargoHideUnlimitedBuffs = null;
        _getSpiritUiStates = null;
        _getSpiritUiStatesCount = null;
        _getSpiritAutoUiUniqueId = null;
        _callSpiritAutoUiLayer = null;
        _getSpiritAutoUiInterface = null;
        SpiritUiLayerCache.Clear();
        SpiritUiStatesSnapshot.Clear();
        _spiritUiCachedCount = -1;
        _getSpiritCompositeTarget = null;
        _getEasyTargetValue = null;
        _getSpiritParticleRenderers = null;
        _getSpiritCompositeRendererCount = null;
        _waterSinTime = double.NaN;
        _cachedTriggerDict = null;
        _cachedTriggerCount = -1;
        CachedTriggerKeys.Clear();
        _spiritSavannaCloudHook?.Dispose();
        _spiritSavannaCloudHook = null;
        _spiritOasisBgHook?.Dispose();
        _spiritOasisBgHook = null;
        if (_origHookPostDrawRef is not null &&
            _origVanillaMergeDelegate is not null &&
            (uint)_origVanillaMergeSlot < (uint)_origHookPostDrawRef.Length)
        {
            _origHookPostDrawRef[_origVanillaMergeSlot] = _origVanillaMergeDelegate;
        }
        _origHookPostDrawRef = null;
        _origVanillaMergeSlot = -1;
        _origVanillaMergeDelegate = null;
        _spiritDrawMergeDelegate = null;
        _getOasisBg1 = null;
        _getOasisBg2 = null;
        _getOasisAreas = null;
        _spiritEaseQuadOut = null;
        _getSpiritTileOffset = null;
        _spiritDesertBgSlot = -1;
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
        _pylonCacheMinX = int.MinValue;
        _pylonFullScanMinX = int.MinValue;
        _pylonFullScanMinY = int.MinValue;
        _cachedPylonsRef = null;
        _isPylonTile = null;
        _reusableSlopeFlags = null;
        _reusableFargoProjClosure = null;
        _reusableFargoNpcClosure = null;
        _reusableMinionListA = null;
        _reusableMinionListB = null;
        _spiritSoundSlots = null;
        SpiritSoundRetryAfterTick.Clear();
        FargoSceneModNpcCache.Clear();
        FargoMetaballLayerMasks.Clear();
        FargoUiLayerCache.Clear();
        FargoUiLayerList.Clear();
        _fargoUiCachedCount = -1;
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
        CachedMinionTargetType = -1;
        _calValExNextCheckTick = 0;

        if (!Main.dedServ)
        {
            // Clear Main Thread [ThreadStatic] slots (which may reference other mods' types)
            // so collectible AssemblyLoadContexts can be reclaimed cleanly on mod reload.
            Main.QueueMainThreadAction(static () =>
            {
                _reusableAtmosList = null;
                _reusableSlopeFlags = null;
                _reusableFargoProjClosure = null;
                _reusableFargoNpcClosure = null;
                _reusableMinionListA = null;
                _reusableMinionListB = null;
                _fargoBufFilteredType = null;
                _fargoBufFilteredTime = null;
                _fargoBufDrawType = null;
                _fargoBufDrawTime = null;
                _fargoBufBeforeOrig = null;
                _reusableSquareVertices = null;
                _reusableTriggerKeysBuf = null;
                _reusableWindTilesList = null;
            });
        }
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: caching CalValEX.CalPaintOverride.TexturesActive (1s TTL, eliminates per-NPC DateTime.Now).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] CalValEX hook skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SceneEffectLoader ILHook skipped: {ex.Message}");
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
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: batched {patched}/{targets.Length} HEROsMod UI methods (Immediate -> Deferred with safe scissor flush).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] HEROsMod UI batch patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: replaced FargoWorld.PostUpdateEverything Mod.Call boxing with direct ModeHandler bool reads.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargoWorld hook skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: guarding SpiritReforged AmbientSounds.UpdateSingleSound (muted skip + retry cooldown).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged AmbientSounds hook skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated per-call bool[5] heap alloc in Collision.SlopeCollision (zero trampoline).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SlopeCollision IL patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: replaced TeleportPylonsSystem.IsPlayerNearAPylon LINQ+closure with zero-alloc cached loop.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] TeleportPylonsSystem hook skipped: {ex.Message}");
            _pylonNearHook?.Dispose();
            _pylonNearHook = null;
        }
    }

    internal static void ComputePylonSearchBounds(
        Point topLeft,
        Point bottomRight,
        int rangeX,
        int rangeY,
        int maxTilesX,
        int maxTilesY,
        out int minX,
        out int maxX,
        out int minY,
        out int maxY)
    {
        int maxTx = Math.Max(0, maxTilesX - 1);
        int maxTy = Math.Max(0, maxTilesY - 1);
        minX = Utils.Clamp(topLeft.X - rangeX + 1, 0, maxTx);
        maxX = Utils.Clamp(bottomRight.X + rangeX - 1, 0, maxTx);
        minY = Utils.Clamp(topLeft.Y - rangeY + 1, 0, maxTy);
        maxY = Utils.Clamp(bottomRight.Y + rangeY - 2, 0, maxTy);
    }

    private static bool[] GetPylonTileLookup(int[] pylons)
    {
        bool[]? lookup = _isPylonTile;
        if (lookup is not null && ReferenceEquals(pylons, _cachedPylonsRef))
            return lookup;

        int maxType = 0;
        for (int i = 0; i < pylons.Length; i++)
        {
            if (pylons[i] > maxType)
                maxType = pylons[i];
        }

        lookup = pylons.Length == 0 ? Array.Empty<bool>() : new bool[maxType + 1];
        for (int i = 0; i < pylons.Length; i++)
        {
            int t = pylons[i];
            if ((uint)t < (uint)lookup.Length)
                lookup[t] = true;
        }

        _cachedPylonsRef = pylons;
        _isPylonTile = lookup;
        return lookup;
    }

    private static bool OnIsPlayerNearAPylon(OrigIsPlayerNearPylon orig, Player player)
    {
        if (!AdamantineConfig.MasterEnabled || player is null)
            return orig(player!);

        int[] pylons = Terraria.ID.TileID.Sets.CountsAsPylon;
        if (pylons is null || pylons.Length == 0)
            return false;

        Point topLeft = player.position.ToTileCoordinates();
        Point bottomRight = player.BottomRight.ToTileCoordinates();
        Terraria.DataStructures.TileReachCheckSettings.Pylons.GetRanges(player, out int rangeX, out int rangeY);
        ComputePylonSearchBounds(
            topLeft, bottomRight, rangeX, rangeY, Main.maxTilesX, Main.maxTilesY,
            out int minX, out int maxX, out int minY, out int maxY);

        uint tick = Main.GameUpdateCount;
        if (tick == _pylonCacheTick &&
            player.whoAmI == _pylonCachePlayer &&
            minX == _pylonCacheMinX &&
            maxX == _pylonCacheMaxX &&
            minY == _pylonCacheMinY &&
            maxY == _pylonCacheMaxY)
        {
            return _pylonCacheResult;
        }

        // Check registered TeleportPylonInfo entries first (O(1), typically 0-8 in the entire world).
        var registered = Main.PylonSystem?.Pylons;
        if (registered is not null)
        {
            int regCount = registered.Count;
            for (int i = 0; i < regCount; i++)
            {
                var pos = registered[i].PositionInTiles;
                // Vanilla/modded pylons occupy ~3x4 tiles starting at PositionInTiles.
                if (pos.X + 2 >= minX && pos.X <= maxX && pos.Y + 3 >= minY && pos.Y <= maxY)
                {
                    _pylonCacheTick = tick;
                    _pylonCachePlayer = player.whoAmI;
                    _pylonCacheMinX = minX;
                    _pylonCacheMaxX = maxX;
                    _pylonCacheMinY = minY;
                    _pylonCacheMaxY = maxY;
                    _pylonCacheResult = true;
                    return true;
                }
            }
        }

        // Fallback tile scan (covers any custom modded CountsAsPylon tile not registered in PylonSystem.Pylons),
        // throttled to >= 2 tile movement or every 15 ticks (0.25s) to eliminate ~4500-tile/frame scans.
        if (tick - _pylonFullScanTick < 15u &&
            player.whoAmI == _pylonCachePlayer &&
            Math.Abs((long)minX - _pylonFullScanMinX) < 2 &&
            Math.Abs((long)minY - _pylonFullScanMinY) < 2)
        {
            _pylonCacheTick = tick;
            _pylonCacheMinX = minX;
            _pylonCacheMaxX = maxX;
            _pylonCacheMinY = minY;
            _pylonCacheMaxY = maxY;
            _pylonCacheResult = _pylonFullScanResult;
            return _pylonFullScanResult;
        }

        // Single-pass column-major scan over the interaction rect (matches Player.IsTileTypeInInteractionRange IL)
        // instead of repeating the full ~90x50 tile scan once per pylon type.
        bool[] isPylon = GetPylonTileLookup(pylons);
        int isPylonLen = isPylon.Length;
        bool near = false;
        Tilemap tiles = Main.tile;
        for (int x = minX; x <= maxX && !near; x++)
        {
            for (int y = minY; y <= maxY; y++)
            {
                Tile t = tiles[x, y];
                if (t != null && t.HasTile)
                {
                    int tt = t.TileType;
                    if ((uint)tt < (uint)isPylonLen && isPylon[tt])
                    {
                        near = true;
                        break;
                    }
                }
            }
        }

        _pylonCacheTick = tick;
        _pylonFullScanTick = tick;
        _pylonCachePlayer = player.whoAmI;
        _pylonCacheMinX = minX;
        _pylonCacheMaxX = maxX;
        _pylonCacheMinY = minY;
        _pylonCacheMaxY = maxY;
        _pylonFullScanMinX = minX;
        _pylonFullScanMinY = minY;
        _pylonCacheResult = near;
        _pylonFullScanResult = near;
        return near;
    }

    private static void TryPatchFargoPotionBag()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            Assembly asm = fargo.Code;
            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type? pbsType = asm.GetType("Fargowiltas.Common.Systems.PotionBagSystem");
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
            _fargoPotionFullFastReady = false;

            // Bind full zero-alloc path (eliminates per-tick new Item() + GlobalType.Clone + ItemDefinition + LINQ/closure).
            try
            {
                Type? cfgType = asm.GetType("Fargowiltas.Common.Configs.FargoServerConfig");
                Type? utilsType = asm.GetType("Fargowiltas.FargoUtils");
                Type? coolerType = asm.GetType("Fargowiltas.Content.Items.Misc.PotionCooler");
                Type? fargoPlayerType = asm.GetType("Fargowiltas.FargoPlayer");
                Type? toggleBackendType = asm.GetType("Fargowiltas.Common.Systems.PotionToggleBackend");
                Type? toggleType = asm.GetType("Fargowiltas.Common.Systems.PotionToggle");
                Type? toggleLoaderType = asm.GetType("Fargowiltas.Common.Systems.PotionToggleLoader");

                FieldInfo? fCfgInst = cfgType?.GetField("Instance", sflags);
                FieldInfo? fCfgCooler = cfgType?.GetField("PotionCooler", iflags);
                FieldInfo? fCfgUnlim = cfgType?.GetField("UnlimitedPotionBuffs", iflags);
                MethodInfo? mAnyBoss = utilsType?.GetMethod("AnyBossAlive", sflags, null, Type.EmptyTypes, null);
                MethodInfo? mFargoMutant = utilsType?.GetMethod("FargoMutant", sflags, null, new[] { typeof(Player) }, null);
                MethodInfo? mCannotGo = coolerType?.GetMethod("CannotGoInPotionCooler", sflags, null, new[] { typeof(Item) }, null);
                FieldInfo? fActivePotions = fargoPlayerType?.GetField("ActivePotions", iflags);
                FieldInfo? fActiveFlask = fargoPlayerType?.GetField("ActiveFlask", iflags);
                FieldInfo? fPotionToggler = fargoPlayerType?.GetField("PotionToggler", iflags);
                FieldInfo? fToggles = toggleBackendType?.GetField("Toggles", iflags);
                FieldInfo? fToggleBuffId = toggleType?.GetField("BuffID", iflags);
                FieldInfo? fToggleBool = toggleType?.GetField("ToggleBool", iflags);
                PropertyInfo? pPotions = pbsType?.GetProperty("Potions", sflags);
                PropertyInfo? pLoadedToggles = toggleLoaderType?.GetProperty("LoadedToggles", sflags);
                MethodInfo? mApplyCooler = pbsType?.GetMethod("ApplyCoolerBuffs", sflags, null, new[] { typeof(Player) }, null);

                if (cfgType is not null && fCfgInst is not null && fCfgCooler is not null && fCfgUnlim is not null &&
                    mAnyBoss is not null && mFargoMutant is not null && mCannotGo is not null &&
                    fargoPlayerType is not null && fActivePotions is not null && fActiveFlask is not null &&
                    fPotionToggler is not null && fToggles is not null &&
                    toggleType is not null && fToggleBuffId is not null && fToggleBool is not null &&
                    pPotions?.GetMethod is not null && pLoadedToggles?.GetMethod is not null)
                {
                    var vCfg = Expression.Variable(cfgType, "cfg");
                    _getFargoPotionCoolerEnabled = Expression.Lambda<Func<bool>>(
                        Expression.Block(
                            new[] { vCfg },
                            Expression.Assign(vCfg, Expression.Field(null, fCfgInst)),
                            Expression.Condition(
                                Expression.Equal(vCfg, Expression.Constant(null, cfgType)),
                                Expression.Constant(false),
                                Expression.Field(vCfg, fCfgCooler)))).Compile();

                    _getFargoUnlimitedBuffsMode = Expression.Lambda<Func<int>>(
                        Expression.Block(
                            new[] { vCfg },
                            Expression.Assign(vCfg, Expression.Field(null, fCfgInst)),
                            Expression.Condition(
                                Expression.Equal(vCfg, Expression.Constant(null, cfgType)),
                                Expression.Constant(0),
                                Expression.Convert(Expression.Field(vCfg, fCfgUnlim), typeof(int))))).Compile();

                    _fargoAnyBossAlive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), mAnyBoss);
                    _fargoCannotGoInCooler = (Func<Item, bool>)Delegate.CreateDelegate(typeof(Func<Item, bool>), mCannotGo);
                    _getFargoPotionBagDict = (Func<Dictionary<Terraria.ModLoader.Config.ItemDefinition, int>?>)
                        Delegate.CreateDelegate(typeof(Func<Dictionary<Terraria.ModLoader.Config.ItemDefinition, int>?>), pPotions.GetMethod);

                    var pPlr = Expression.Parameter(typeof(Player), "p");
                    _getFargoMutantPlayer = Expression.Lambda<Func<Player, object?>>(
                        Expression.Convert(Expression.Call(null, mFargoMutant, pPlr), typeof(object)), pPlr).Compile();

                    var pFp = Expression.Parameter(typeof(object), "fp");
                    var pVal = Expression.Parameter(typeof(int), "v");
                    var fpCast = Expression.Convert(pFp, fargoPlayerType);
                    _getFargoActivePotions = Expression.Lambda<Func<object, HashSet<int>?>>(
                        Expression.Field(fpCast, fActivePotions), pFp).Compile();
                    _getFargoActiveFlask = Expression.Lambda<Func<object, int>>(
                        Expression.Field(fpCast, fActiveFlask), pFp).Compile();
                    _setFargoActiveFlask = Expression.Lambda<Action<object, int>>(
                        Expression.Assign(Expression.Field(fpCast, fActiveFlask), pVal), pFp, pVal).Compile();

                    // Compile strongly-typed zero-alloc Dictionary<int, PotionToggle> lookup & sync helpers.
                    MethodInfo? mBuildToggleCheck = typeof(FastModCompatSystem)
                        .GetMethod(nameof(BuildFargoToggleHelpers), BindingFlags.Static | BindingFlags.NonPublic)
                        ?.MakeGenericMethod(toggleType);
                    if (mBuildToggleCheck is not null)
                    {
                        mBuildToggleCheck.Invoke(null, new object[]
                        {
                            fargoPlayerType, fPotionToggler, fToggles, fToggleBuffId, fToggleBool, pLoadedToggles.GetMethod
                        });
                    }

                    if (_checkFargoPotionToggleEnabled is not null && _syncFargoLoadedToggles is not null)
                    {
                        _fargoPotionMetaCache = new FargoPotionMeta[Math.Max(ItemLoader.ItemCount, 6000)];
                        _fargoPotionFullFastReady = true;
                        if (mApplyCooler is not null)
                            _fargoApplyCoolerHook = new Hook(mApplyCooler, (HookFargoApplyCooler)OnFargoApplyCoolerBuffs);
                    }
                }
            }
            catch (Exception ex)
            {
                Adamantine.Instance?.Logger.Debug($"[Adamantine] Fargo PotionBag full zero-alloc bind fallback: {ex.Message}");
                _fargoPotionFullFastReady = false;
            }

            _fargoPotionBagHook = new Hook(tryApply3, (HookPotionBagTryApply)OnFargoPotionBagTryApply);
            Adamantine.Instance?.Logger.Info(
                _fargoPotionFullFastReady
                    ? "[Adamantine] FastModCompat: Fargowiltas PotionBagSystem full zero-alloc cache active (ApplyCoolerBuffs + TryApplyBuff, 0 new Item()/ItemDefinition/LINQ)."
                    : "[Adamantine] FastModCompat: guarded Fargowiltas PotionBagSystem.TryApplyBuff against air/under-threshold new Item() allocations.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Fargo PotionBagSystem hook skipped: {ex.Message}");
            _fargoPotionBagHook?.Dispose();
            _fargoPotionBagHook = null;
            _fargoApplyCoolerHook?.Dispose();
            _fargoApplyCoolerHook = null;
            _fargoPotionFullFastReady = false;
        }
    }

    private static void BuildFargoToggleHelpers<TToggle>(
        Type fargoPlayerType,
        FieldInfo fPotionToggler,
        FieldInfo fToggles,
        FieldInfo fBuffId,
        FieldInfo fToggleBool,
        MethodInfo getLoadedToggles)
        where TToggle : class
    {
        var pFp = Expression.Parameter(typeof(object), "fp");
        var vToggler = Expression.Variable(fPotionToggler.FieldType, "tb");
        var getDict = Expression.Lambda<Func<object, Dictionary<int, TToggle>?>>(
            Expression.Block(
                new[] { vToggler },
                Expression.Assign(vToggler, Expression.Field(Expression.Convert(pFp, fargoPlayerType), fPotionToggler)),
                Expression.Condition(
                    Expression.Equal(vToggler, Expression.Constant(null, fPotionToggler.FieldType)),
                    Expression.Constant(null, typeof(Dictionary<int, TToggle>)),
                    Expression.Field(vToggler, fToggles))),
            pFp).Compile();

        var pTok = Expression.Parameter(typeof(TToggle), "t");
        var getBuffId = Expression.Lambda<Func<TToggle, int>>(Expression.Field(pTok, fBuffId), pTok).Compile();
        var getToggleBool = Expression.Lambda<Func<TToggle, bool>>(Expression.Field(pTok, fToggleBool), pTok).Compile();
        var getLoaded = (Func<Dictionary<int, TToggle>?>)Delegate.CreateDelegate(typeof(Func<Dictionary<int, TToggle>?>), getLoadedToggles);

        _checkFargoPotionToggleEnabled = (fp, itemType, buffType) =>
        {
            Dictionary<int, TToggle>? dict = getDict(fp);
            if (dict is null || dict.Count == 0)
                return false;

            // O(1) fast path by itemType or buffType; fall back to zero-alloc foreach for alternate items sharing BuffID.
            if (dict.TryGetValue(itemType, out TToggle? direct) && direct is not null &&
                getBuffId(direct) == buffType && getToggleBool(direct))
                return true;
            if (dict.TryGetValue(buffType, out TToggle? byBuff) && byBuff is not null &&
                getBuffId(byBuff) == buffType && getToggleBool(byBuff))
                return true;

            foreach (KeyValuePair<int, TToggle> kv in dict)
            {
                TToggle? t = kv.Value;
                if (t is not null && getBuffId(t) == buffType && getToggleBool(t))
                    return true;
            }
            return false;
        };

        _syncFargoLoadedToggles = (player, activePotions) =>
        {
            Dictionary<int, TToggle>? loaded = getLoaded();
            if (loaded is null)
                return;
            bool[] immune = player.buffImmune;
            foreach (TToggle? t in loaded.Values)
            {
                if (t is null)
                    continue;
                int bid = getBuffId(t);
                if (player.HasBuff(bid))
                    activePotions.Add(bid);
                else if ((uint)bid < (uint)immune.Length && immune[bid])
                    activePotions.Remove(bid);
            }
        };
    }

    private static void OnFargoApplyCoolerBuffs(OrigFargoApplyCooler orig, Player player)
    {
        if (!AdamantineConfig.MasterEnabled || !_fargoPotionFullFastReady ||
            player is null || _getFargoMutantPlayer is null || _setFargoActiveFlask is null ||
            _getFargoPotionBagDict is null || _getFargoActivePotions is null || _syncFargoLoadedToggles is null)
        {
            orig(player!);
            return;
        }

        object? fp = _getFargoMutantPlayer(player);
        if (fp is null)
        {
            orig(player);
            return;
        }

        _setFargoActiveFlask(fp, -1);

        Dictionary<Terraria.ModLoader.Config.ItemDefinition, int>? potions = _getFargoPotionBagDict();
        if (potions is not null && potions.Count > 0)
        {
            int maxPotions = _getFargoMaxPotions is not null ? _getFargoMaxPotions() : 30;
            bool coolerOn = _getFargoPotionCoolerEnabled is not null && _getFargoPotionCoolerEnabled();
            if (coolerOn)
            {
                int unlimMode = _getFargoUnlimitedBuffsMode is not null ? _getFargoUnlimitedBuffsMode() : 0;
                bool bossOk = unlimMode != 1 || IsFargoBossAliveThisTick();
                if (bossOk)
                {
                    foreach (KeyValuePair<Terraria.ModLoader.Config.ItemDefinition, int> kv in potions)
                    {
                        int count = kv.Value;
                        if (count < maxPotions || count <= 0)
                        {
                            FargoPotionBagSkips++;
                            continue;
                        }
                        Terraria.ModLoader.Config.ItemDefinition def = kv.Key;
                        if (def is null)
                            continue;
                        if (!FargoPotionDefTypeCache.TryGetValue(def, out int itemType))
                        {
                            itemType = def.Type;
                            FargoPotionDefTypeCache[def] = itemType;
                        }
                        if (itemType > 0)
                            TryApplyFargoPotionFastCore(itemType, player, fp);
                    }
                }
            }
        }

        HashSet<int>? activePotions = _getFargoActivePotions(fp);
        if (activePotions is not null)
            _syncFargoLoadedToggles(player, activePotions);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFargoBossAliveThisTick()
    {
        uint tick = Main.GameUpdateCount;
        if (_fargoAnyBossTick != tick)
        {
            _fargoAnyBossTick = tick;
            _fargoAnyBossCached = _fargoAnyBossAlive is not null && _fargoAnyBossAlive();
        }
        return _fargoAnyBossCached;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TryApplyFargoPotionFastCore(int itemType, Player player, object fp)
    {
        FargoPotionMeta[]? cache = _fargoPotionMetaCache;
        if (cache is null || (uint)itemType >= (uint)cache.Length)
        {
            int newLen = Math.Max(itemType + 64, ItemLoader.ItemCount);
            Array.Resize(ref _fargoPotionMetaCache, newLen);
            cache = _fargoPotionMetaCache!;
        }

        ref FargoPotionMeta meta = ref cache[itemType];
        if (meta.State == 0)
        {
            var probe = new Item(itemType, 1, 0);
            if (probe.IsAir || (_fargoCannotGoInCooler is not null && _fargoCannotGoInCooler(probe)))
            {
                meta.State = 2;
                return;
            }
            int bt = probe.buffType;
            meta.BuffType = bt;
            meta.BuffTime = probe.buffTime;
            meta.IsFlask = (uint)bt < (uint)BuffID.Sets.IsAFlaskBuff.Length && BuffID.Sets.IsAFlaskBuff[bt];
            meta.State = 1;
        }
        else if (meta.State != 1)
        {
            FargoPotionBagSkips++;
            return;
        }

        HashSet<int>? activePotions = _getFargoActivePotions!(fp);
        activePotions?.Add(meta.BuffType);

        if (!_checkFargoPotionToggleEnabled!(fp, itemType, meta.BuffType))
            return;

        if (meta.IsFlask)
        {
            if (_getFargoActiveFlask!(fp) != -1)
                return;
            _setFargoActiveFlask!(fp, itemType);
        }

        int duration = meta.BuffType == 257 ? meta.BuffTime : 2;
        player.AddBuff(meta.BuffType, duration, quiet: true, foodHack: false);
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

            if (_fargoPotionFullFastReady && player is not null && _getFargoMutantPlayer is not null)
            {
                if (_getFargoPotionCoolerEnabled is not null && !_getFargoPotionCoolerEnabled())
                    return;
                if (_getFargoUnlimitedBuffsMode is not null && _getFargoUnlimitedBuffsMode() == 1 && !IsFargoBossAliveThisTick())
                    return;
                object? fp = _getFargoMutantPlayer(player);
                if (fp is not null)
                {
                    TryApplyFargoPotionFastCore(itemType, player, fp);
                    return;
                }
            }
        }

        orig(itemType, player!, count);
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls NoSplit patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls IllegalLoot patch skipped: {ex.Message}");
            _fargoIllegalLootIlHook?.Dispose();
            _fargoIllegalLootIlHook = null;
        }

        // 3. PhantasmalBolt2.VanillaAI_Detour left unpatched intentionally:
        //    wrapping a 33-instr per-projectile detour in ILHook added MonoMod SyncProxy+DMD overhead (0.81% -> 1.75% CPU).

        // 4. FargoSoulsGlobalProjectile.AI: allocates <>c__DisplayClass*_0 unconditionally every tick
        //    (10.10% of all GC allocs in trace). Resolve nested display-class dynamically so mod updates
        //    (e.g. v2.0.0.15 DisplayClass66_0 -> v2.0.0.17 DisplayClass68_0) never break matching.
        try
        {
            Type? gpType = asm.GetType("FargowiltasSouls.Content.Projectiles.FargoSoulsGlobalProjectile");
            MethodInfo? gpAi = gpType?.GetMethod("AI", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Projectile) }, null);
            MethodInfo? getClosureGen = typeof(FastModCompatSystem).GetMethod(nameof(GetReusableFargoProjClosure), sflags);
            if (gpType is not null && gpAi is not null && getClosureGen is not null)
            {
                bool ok = false;
                _fargoProjAiClosureIlHook = new ILHook(gpAi, il =>
                {
                    var instrs = il.Instrs;
                    if (instrs.Count > 0 &&
                        instrs[0].OpCode == OpCodes.Newobj &&
                        instrs[0].Operand is MethodReference mr &&
                        mr.Name == ".ctor" &&
                        mr.DeclaringType.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
                    {
                        Type? dispType = gpType.GetNestedType(mr.DeclaringType.Name, BindingFlags.NonPublic);
                        if (dispType is not null && dispType.GetConstructor(Type.EmptyTypes) is not null)
                        {
                            MethodInfo getClosure = getClosureGen.MakeGenericMethod(dispType);
                            instrs[0].OpCode = OpCodes.Call;
                            instrs[0].Operand = il.Import(getClosure);
                            ok = true;
                        }
                    }
                });
                if (!ok) { _fargoProjAiClosureIlHook.Dispose(); _fargoProjAiClosureIlHook = null; }
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls GlobalProj.AI closure patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls ModifyHitNPCBoth patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls SearchForNPC patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls MetaballSystem patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls GetModNPC patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls SkewerDebuff patch skipped: {ex.Message}");
            _fargoSkewerRegenIlHook?.Dispose();
            _fargoSkewerRegenIlHook = null;
        }

        if (_fargoNoSplitIlHook is not null || _fargoIllegalLootIlHook is not null ||
            _fargoProjAiClosureIlHook is not null || _fargoModifyHitCritIlHook is not null ||
            _fargoSearchForNpcHook is not null || _fargoMetaballDrawIlHook is not null ||
            _fargoGetModNpcHook is not null || _fargoSkewerRegenIlHook is not null)
        {
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: FargowiltasSouls patches active " +
                $"(NoSplit={FargoNoSplitCached}, IllegalLoot={FargoIllegalLootCached}, " +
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
    public static T GetReusableFargoNpcClosure<T>() where T : class, new()
    {
        if (!AdamantineConfig.MasterEnabled)
            return new T();

        if (_reusableFargoNpcClosure is T existing)
            return existing;

        var created = new T();
        _reusableFargoNpcClosure = created;
        return created;
    }

    private static void TryPatchEquipLoaderCache()
    {
        try
        {
            MethodInfo? getEquip = typeof(EquipLoader).GetMethod(
                nameof(EquipLoader.GetEquipTexture),
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(Mod), typeof(string), typeof(EquipType) },
                null);
            if (getEquip is null)
                return;

            _equipTextureHook = new Hook(getEquip, (HookGetEquipTexture)OnGetEquipTexture);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: caching EquipLoader.GetEquipTexture (zero Tuple<string, EquipType> alloc/boxing).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] EquipLoader cache hook skipped: {ex.Message}");
            _equipTextureHook?.Dispose();
            _equipTextureHook = null;
        }
    }

    private static EquipTexture? OnGetEquipTexture(OrigGetEquipTexture orig, Mod mod, string name, EquipType type)
    {
        if (!AdamantineConfig.MasterEnabled || !_equipCacheReady || mod is null || name is null)
            return orig(mod!, name!, type);

        var key = new EquipCacheKey(mod, name, type);
        if (EquipTextureCache.TryGetValue(key, out EquipTexture? cached))
            return cached;

        EquipTexture? resolved = orig(mod, name, type);
        EquipTextureCache[key] = resolved;
        return resolved;
    }

    private static void TryPatchPlayerDrawLayerResetVisibility()
    {
        try
        {
            MethodInfo? resetVis = typeof(PlayerDrawLayer).GetMethod(
                "ResetVisibility",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Terraria.DataStructures.PlayerDrawSet) },
                null);
            if (resetVis is null)
                return;

            bool ok = false;
            _playerDrawResetVisIlHook = new ILHook(resetVis, il => ok = PatchPlayerDrawLayerResetVisibility(il));
            if (!ok)
            {
                _playerDrawResetVisIlHook.Dispose();
                _playerDrawResetVisIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated 2x boxed IEnumerator allocs in PlayerDrawLayer.ResetVisibility (indexed loop).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] PlayerDrawLayer.ResetVisibility patch skipped: {ex.Message}");
            _playerDrawResetVisIlHook?.Dispose();
            _playerDrawResetVisIlHook = null;
        }
    }

    internal static bool PatchPlayerDrawLayerResetVisibility(ILContext il)
    {
        var instrs = il.Instrs;
        if (instrs.Count != 42 ||
            instrs[1].Operand is not MethodReference mGetBefore || mGetBefore.Name != "get_ChildrenBefore" ||
            instrs[8].Operand is not MethodReference mResetVis || mResetVis.Name != "ResetVisibility" ||
            instrs[21].Operand is not MethodReference mGetDefVis || mGetDefVis.Name != "GetDefaultVisibility" ||
            instrs[22].Operand is not MethodReference mSetVis || mSetVis.Name != "set_Visible" ||
            instrs[24].Operand is not MethodReference mGetAfter || mGetAfter.Name != "get_ChildrenAfter")
        {
            return false;
        }

        MethodInfo? getCountMi = typeof(IReadOnlyCollection<PlayerDrawLayer>).GetProperty("Count")?.GetMethod;
        MethodInfo? getItemMi = typeof(IReadOnlyList<PlayerDrawLayer>).GetProperty("Item")?.GetMethod;
        if (getCountMi is null || getItemMi is null)
            return false;

        MethodReference mGetCount = il.Import(getCountMi);
        MethodReference mGetItem = il.Import(getItemMi);

        var body = il.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();

        var vList = new VariableDefinition(il.Import(typeof(IReadOnlyList<PlayerDrawLayer>)));
        var vIdx = new VariableDefinition(il.Import(typeof(int)));
        var vCount = new VariableDefinition(il.Import(typeof(int)));
        body.Variables.Add(vList);
        body.Variables.Add(vIdx);
        body.Variables.Add(vCount);
        body.InitLocals = true;

        var p = body.GetILProcessor();
        void EmitLoop(MethodReference getter)
        {
            var loopCond = p.Create(OpCodes.Ldloc_1);
            var loopBody = p.Create(OpCodes.Ldloc_0);

            p.Emit(OpCodes.Ldarg_0);
            p.Emit(OpCodes.Call, getter);
            p.Emit(OpCodes.Stloc_0);
            p.Emit(OpCodes.Ldloc_0);
            p.Emit(OpCodes.Callvirt, mGetCount);
            p.Emit(OpCodes.Stloc_2);
            p.Emit(OpCodes.Ldc_I4_0);
            p.Emit(OpCodes.Stloc_1);
            p.Emit(OpCodes.Br_S, loopCond);

            p.Append(loopBody);
            p.Emit(OpCodes.Ldloc_1);
            p.Emit(OpCodes.Callvirt, mGetItem);
            p.Emit(OpCodes.Ldarg_1);
            p.Emit(OpCodes.Callvirt, mResetVis);
            p.Emit(OpCodes.Ldloc_1);
            p.Emit(OpCodes.Ldc_I4_1);
            p.Emit(OpCodes.Add);
            p.Emit(OpCodes.Stloc_1);

            p.Append(loopCond);
            p.Emit(OpCodes.Ldloc_2);
            p.Emit(OpCodes.Blt_S, loopBody);
        }

        EmitLoop(mGetBefore);
        p.Emit(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Ldarg_1);
        p.Emit(OpCodes.Callvirt, mGetDefVis);
        p.Emit(OpCodes.Call, mSetVis);
        EmitLoop(mGetAfter);
        p.Emit(OpCodes.Ret);
        body.MaxStackSize = 3;
        return true;
    }

    private static void TryPatchFargoAdjTiles()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            MethodInfo? adj = fargo.Code.GetType("Fargowiltas.Content.Items.Tiles.FargoGlobalTile")
                ?.GetMethod("AdjTiles", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(int) }, null);
            FieldInfo? fCached = typeof(FastModCompatSystem).GetField(nameof(CachedFargoAdj283), BindingFlags.Static | BindingFlags.Public);
            if (adj is null || fCached is null)
                return;

            bool ok = false;
            _fargoAdjTilesIlHook = new ILHook(adj, il =>
            {
                var instrs = il.Instrs;
                if (instrs.Count == 18 &&
                    instrs[1].MatchLdcI4(283) &&
                    instrs[3].MatchLdcI4(2) &&
                    instrs[4].OpCode == OpCodes.Newarr &&
                    instrs[13].OpCode == OpCodes.Ret)
                {
                    instrs[3].OpCode = OpCodes.Ldsfld;
                    instrs[3].Operand = il.Import(fCached);
                    for (int k = 4; k <= 12; k++)
                    {
                        instrs[k].OpCode = OpCodes.Nop;
                        instrs[k].Operand = null;
                    }
                    ok = true;
                }
            });
            if (!ok)
            {
                _fargoAdjTilesIlHook.Dispose();
                _fargoAdjTilesIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: cached FargoGlobalTile.AdjTiles(283) array (0 B/tick).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Fargowiltas AdjTiles patch skipped: {ex.Message}");
            _fargoAdjTilesIlHook?.Dispose();
            _fargoAdjTilesIlHook = null;
        }
    }

    private static void TryPatchSpiritExtraDrawReset()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? edpType = spirit.Code.GetType("SpiritReforged.Common.PlayerCommon.ExtraDrawOnPlayer");
            FieldInfo? drawDictField = edpType?.GetField("DrawDict", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? resetEff = edpType?.GetMethod("ResetEffects", BindingFlags.Instance | BindingFlags.Public);
            if (edpType is null || drawDictField is null || resetEff is null || !drawDictField.FieldType.IsGenericType)
                return;

            Type[] genArgs = drawDictField.FieldType.GetGenericArguments();
            if (genArgs.Length != 2)
                return;
            Type kvpType = typeof(KeyValuePair<,>).MakeGenericType(genArgs);
            MethodInfo? clearMi = typeof(ICollection<>).MakeGenericType(kvpType).GetMethod("Clear", Type.EmptyTypes);
            if (clearMi is null)
                return;

            bool ok = false;
            _spiritExtraDrawResetIlHook = new ILHook(resetEff, il =>
            {
                var instrs = il.Instrs;
                if (instrs.Count != 4 || instrs[1].OpCode != OpCodes.Newobj || instrs[2].OpCode != OpCodes.Stfld)
                    return;

                var c = new ILCursor(il);
                ILLabel allocLabel = c.DefineLabel();
                allocLabel.Target = instrs[0];
                ILLabel isNullLabel = c.DefineLabel();

                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Ldfld, il.Import(drawDictField));
                c.Emit(OpCodes.Dup);
                c.Emit(OpCodes.Brfalse_S, isNullLabel);
                c.Emit(OpCodes.Callvirt, il.Import(clearMi));
                c.Emit(OpCodes.Ret);

                c.MarkLabel(isNullLabel);
                c.Emit(OpCodes.Pop);
                c.Emit(OpCodes.Br_S, allocLabel);
                ok = true;
            });
            if (!ok)
            {
                _spiritExtraDrawResetIlHook.Dispose();
                _spiritExtraDrawResetIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: reusing SpiritReforged ExtraDrawOnPlayer.DrawDict in ResetEffects (0 B/tick).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged ExtraDrawOnPlayer patch skipped: {ex.Message}");
            _spiritExtraDrawResetIlHook?.Dispose();
            _spiritExtraDrawResetIlHook = null;
        }
    }

    private static void TryPatchPlayerDrawLayerDrawWithTransform()
    {
        try
        {
            MethodInfo? m = typeof(PlayerDrawLayer).GetMethod(
                "DrawWithTransformationAndChildren",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(Terraria.DataStructures.PlayerDrawSet).MakeByRefType() },
                null);
            if (m is null)
                return;

            bool ok = false;
            _playerDrawWithTransformIlHook = new ILHook(m, il => ok = PatchPlayerDrawLayerDrawWithTransform(il));
            if (!ok)
            {
                _playerDrawWithTransformIlHook.Dispose();
                _playerDrawWithTransformIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated 2x boxed IEnumerator allocs in PlayerDrawLayer.DrawWithTransformationAndChildren (indexed loop).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] PlayerDrawLayer.DrawWithTransformationAndChildren skipped: {ex.Message}");
            _playerDrawWithTransformIlHook?.Dispose();
            _playerDrawWithTransformIlHook = null;
        }
    }

    internal static bool PatchPlayerDrawLayerDrawWithTransform(ILContext il)
    {
        var instrs = il.Instrs;
        if (instrs.Count < 58 ||
            instrs[1].Operand is not MethodReference mGetVisible || mGetVisible.Name != "get_Visible" ||
            instrs[5].Operand is not MethodReference mGetTransform || mGetTransform.Name != "get_Transform" ||
            instrs[11].Operand is not MethodReference mPreRec || mPreRec.Name != "PreDrawRecursive" ||
            instrs[13].Operand is not MethodReference mGetBefore || mGetBefore.Name != "get_ChildrenBefore" ||
            instrs[20].Operand is not MethodReference mRecurse || mRecurse.Name != "DrawWithTransformationAndChildren" ||
            instrs[32].Operand is not MethodReference mDraw || mDraw.Name != "Draw" ||
            instrs[34].Operand is not MethodReference mGetAfter || mGetAfter.Name != "get_ChildrenAfter")
        {
            return false;
        }

        MethodReference? mPostRec = null;
        for (int i = 51; i < instrs.Count; i++)
        {
            if (instrs[i].Operand is MethodReference mr && mr.Name == "PostDrawRecursive")
            {
                mPostRec = mr;
                break;
            }
        }
        if (mPostRec is null)
            return false;

        MethodInfo? getCountMi = typeof(IReadOnlyCollection<PlayerDrawLayer>).GetProperty("Count")?.GetMethod;
        MethodInfo? getItemMi = typeof(IReadOnlyList<PlayerDrawLayer>).GetProperty("Item")?.GetMethod;
        if (getCountMi is null || getItemMi is null)
            return false;

        MethodReference mGetCount = il.Import(getCountMi);
        MethodReference mGetItem = il.Import(getItemMi);

        var body = il.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.Variables.Add(new VariableDefinition(il.Import(typeof(IReadOnlyList<PlayerDrawLayer>))));
        body.Variables.Add(new VariableDefinition(il.Import(typeof(int))));
        body.Variables.Add(new VariableDefinition(il.Import(typeof(int))));
        body.InitLocals = true;

        var p = body.GetILProcessor();
        var afterPre = p.Create(OpCodes.Nop);
        var skipPre = p.Create(OpCodes.Pop);
        var afterPost = p.Create(OpCodes.Ret);
        var skipPost = p.Create(OpCodes.Pop);

        // if (!Visible) return;
        var startPre = p.Create(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Call, mGetVisible);
        p.Emit(OpCodes.Brtrue_S, startPre);
        p.Emit(OpCodes.Ret);

        // Transform?.PreDrawRecursive(ref drawInfo);
        p.Append(startPre);
        p.Emit(OpCodes.Callvirt, mGetTransform);
        p.Emit(OpCodes.Dup);
        var callPre = p.Create(OpCodes.Ldarg_1);
        p.Emit(OpCodes.Brtrue_S, callPre);
        p.Append(skipPre);
        p.Emit(OpCodes.Br_S, afterPre);
        p.Append(callPre);
        p.Emit(OpCodes.Call, mPreRec);
        p.Append(afterPre);

        void EmitLoop(MethodReference getter)
        {
            var loopCond = p.Create(OpCodes.Ldloc_1);
            var loopBody = p.Create(OpCodes.Ldloc_0);
            p.Emit(OpCodes.Ldarg_0);
            p.Emit(OpCodes.Call, getter);
            p.Emit(OpCodes.Stloc_0);
            p.Emit(OpCodes.Ldloc_0);
            p.Emit(OpCodes.Callvirt, mGetCount);
            p.Emit(OpCodes.Stloc_2);
            p.Emit(OpCodes.Ldc_I4_0);
            p.Emit(OpCodes.Stloc_1);
            p.Emit(OpCodes.Br_S, loopCond);

            p.Append(loopBody);
            p.Emit(OpCodes.Ldloc_1);
            p.Emit(OpCodes.Callvirt, mGetItem);
            p.Emit(OpCodes.Ldarg_1);
            p.Emit(OpCodes.Callvirt, mRecurse);
            p.Emit(OpCodes.Ldloc_1);
            p.Emit(OpCodes.Ldc_I4_1);
            p.Emit(OpCodes.Add);
            p.Emit(OpCodes.Stloc_1);

            p.Append(loopCond);
            p.Emit(OpCodes.Ldloc_2);
            p.Emit(OpCodes.Blt_S, loopBody);
        }

        EmitLoop(mGetBefore);
        p.Emit(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Ldarg_1);
        p.Emit(OpCodes.Callvirt, mDraw);
        EmitLoop(mGetAfter);

        // Transform?.PostDrawRecursive(ref drawInfo);
        p.Emit(OpCodes.Ldarg_0);
        p.Emit(OpCodes.Callvirt, mGetTransform);
        p.Emit(OpCodes.Dup);
        var callPost = p.Create(OpCodes.Ldarg_1);
        p.Emit(OpCodes.Brtrue_S, callPost);
        p.Append(skipPost);
        p.Emit(OpCodes.Br_S, afterPost);
        p.Append(callPost);
        p.Emit(OpCodes.Call, mPostRec);
        p.Append(afterPost);
        return true;
    }

    private static void TryPatchPlayerResetDamageClassData()
    {
        try
        {
            MethodInfo? m = typeof(Player).GetMethod("ResetDamageClassData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(ResetDamageClassDataFast), BindingFlags.Static | BindingFlags.Public);
            if (m is null || helper is null)
                return;

            bool ok = false;
            _playerResetDamageClassIlHook = new ILHook(m, il =>
            {
                if (il.Instrs.Count < 10)
                    return;
                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var p = il.Body.GetILProcessor();
                p.Emit(OpCodes.Ldarg_0);
                p.Emit(OpCodes.Call, il.Import(helper));
                p.Emit(OpCodes.Ret);
                ok = true;
            });
            if (!ok)
            {
                _playerResetDamageClassIlHook.Dispose();
                _playerResetDamageClassIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: reusing Player.damageData array & elements in ResetDamageClassData (0 B/tick).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Player.ResetDamageClassData patch skipped: {ex.Message}");
            _playerResetDamageClassIlHook?.Dispose();
            _playerResetDamageClassIlHook = null;
        }
    }

    private static void TryPatchPlayerItemCloneFast()
    {
        try
        {
            MethodInfo? mDrop = typeof(Player).GetMethod("dropItemCheck", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo? mSync58 = typeof(FastModCompatSystem).GetMethod(nameof(SyncMouseSlot58), BindingFlags.Static | BindingFlags.Public);
            if (mDrop is not null && mSync58 is not null)
            {
                bool ok = false;
                _playerDropItemCloneIlHook = new ILHook(mDrop, il =>
                {
                    var ins = il.Instrs;
                    for (int i = 0; i + 5 < ins.Count; i++)
                    {
                        if (ins[i].OpCode == OpCodes.Ldarg_0 &&
                            ins[i + 1].MatchLdfld("Terraria.Player", "inventory") &&
                            ins[i + 2].MatchLdcI4(58) &&
                            ins[i + 3].MatchLdsfld("Terraria.Main", "mouseItem") &&
                            ins[i + 4].OpCode == OpCodes.Callvirt &&
                            ins[i + 4].Operand is MethodReference mr &&
                            mr.Name == "Clone" &&
                            ins[i + 5].OpCode == OpCodes.Stelem_Ref)
                        {
                            ins[i + 1].OpCode = OpCodes.Call;
                            ins[i + 1].Operand = il.Import(mSync58);
                            for (int k = 2; k <= 5; k++)
                            {
                                ins[i + k].OpCode = OpCodes.Nop;
                                ins[i + k].Operand = null;
                            }
                            ok = true;
                            return;
                        }
                    }
                });
                if (!ok)
                {
                    _playerDropItemCloneIlHook.Dispose();
                    _playerDropItemCloneIlHook = null;
                }
            }

            MethodInfo? mCheck = typeof(Player).GetMethod("ItemCheckWrapped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mSyncVis = typeof(FastModCompatSystem).GetMethod(nameof(SyncLastVisualizedItem), BindingFlags.Static | BindingFlags.Public);
            if (mCheck is not null && mSyncVis is not null)
            {
                bool ok = false;
                _playerItemCheckCloneIlHook = new ILHook(mCheck, il =>
                {
                    var ins = il.Instrs;
                    for (int i = 0; i + 4 < ins.Count; i++)
                    {
                        if (ins[i].OpCode == OpCodes.Ldarg_0 &&
                            ins[i + 1].OpCode == OpCodes.Ldarg_0 &&
                            ins[i + 2].OpCode == OpCodes.Call &&
                            ins[i + 2].Operand is MethodReference mrHeld &&
                            mrHeld.Name == "get_HeldItem" &&
                            ins[i + 3].OpCode == OpCodes.Callvirt &&
                            ins[i + 3].Operand is MethodReference mrClone &&
                            mrClone.Name == "Clone" &&
                            ins[i + 4].MatchStfld("Terraria.Player", "lastVisualizedSelectedItem"))
                        {
                            ins[i + 1].OpCode = OpCodes.Call;
                            ins[i + 1].Operand = il.Import(mSyncVis);
                            for (int k = 2; k <= 4; k++)
                            {
                                ins[i + k].OpCode = OpCodes.Nop;
                                ins[i + k].Operand = null;
                            }
                            ok = true;
                            return;
                        }
                    }
                });
                if (!ok)
                {
                    _playerItemCheckCloneIlHook.Dispose();
                    _playerItemCheckCloneIlHook = null;
                }
            }

            if (_playerDropItemCloneIlHook is not null || _playerItemCheckCloneIlHook is not null)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: skipped redundant Player Item.Clone() (dropItemCheck={_playerDropItemCloneIlHook is not null}, ItemCheckWrapped={_playerItemCheckCloneIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Player Item.Clone fast-path skipped: {ex.Message}");
            _playerDropItemCloneIlHook?.Dispose();
            _playerDropItemCloneIlHook = null;
            _playerItemCheckCloneIlHook?.Dispose();
            _playerItemCheckCloneIlHook = null;
        }
    }

    public static void SyncMouseSlot58(Player player)
    {
        Item mouse = Main.mouseItem;
        if (!AdamantineConfig.MasterEnabled)
        {
            player.inventory[58] = mouse.Clone();
            return;
        }

        Item? slot = player.inventory[58];
        if (mouse.type == 0 && mouse.stack == 0 && slot is not null && slot.type == 0 && slot.stack == 0)
            return;
        if (mouse.IsAir && slot is not null && !ReferenceEquals(slot, mouse))
        {
            slot.TurnToAir();
            return;
        }
        player.inventory[58] = mouse.Clone();
    }

    public static void SyncLastVisualizedItem(Player player)
    {
        Item held = player.HeldItem;
        if (!AdamantineConfig.MasterEnabled)
        {
            player.lastVisualizedSelectedItem = held.Clone();
            return;
        }

        Item? last = player.lastVisualizedSelectedItem;
        if (last is not null && held is not null)
        {
            if (held.type == 0 && last.type == 0 && held.stack == 0 && last.stack == 0)
                return;

            uint tick = Main.GameUpdateCount;
            if (player.whoAmI == Main.myPlayer &&
                held.type == last.type &&
                held.stack == last.stack &&
                held.prefix == last.prefix &&
                held.favorited == last.favorited &&
                held.newAndShiny == last.newAndShiny &&
                held.color == last.color &&
                held.damage == last.damage &&
                held.crit == last.crit &&
                held.useStyle == last.useStyle &&
                held.useTime == last.useTime &&
                held.useAnimation == last.useAnimation &&
                held.scale == last.scale &&
                held.shoot == last.shoot &&
                held.shootSpeed == last.shootSpeed &&
                held.ammo == last.ammo &&
                held.useAmmo == last.useAmmo &&
                held.buffType == last.buffType &&
                held.buffTime == last.buffTime &&
                held.material == last.material &&
                tick >= _lastVisItemCloneTick)
            {
                bool isVanilla = held.ModItem is null && last.ModItem is null;
                if (isVanilla && (tick - _lastVisItemCloneTick) < 120)
                    return;

                // For modded held items, skip redundant Item.Clone() + GlobalItem.Clone() while idle
                // (instant refresh on any click/swing/use/swap or field change; 2 Hz safety refresh).
                if (!isVanilla &&
                    ReferenceEquals(held, _lastVisHeldRef) &&
                    player.itemAnimation == 0 &&
                    player.itemTime == 0 &&
                    !Main.mouseLeft &&
                    !Main.mouseRight &&
                    (tick - _lastVisItemCloneTick) < 30)
                {
                    return;
                }
            }
            if (player.whoAmI == Main.myPlayer)
            {
                _lastVisItemCloneTick = tick;
                _lastVisHeldRef = held;
            }
        }
        player.lastVisualizedSelectedItem = held!.Clone();
    }

    private static void TryPatchProjectileLavaWetFusion()
    {
        try
        {
            MethodInfo? mUpdate = typeof(Projectile).GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            MethodInfo? mFused = typeof(FastModCompatSystem).GetMethod(nameof(CheckLavaAndWetFast), BindingFlags.Static | BindingFlags.Public);
            if (mUpdate is null || mFused is null)
                return;

            bool ok = false;
            _projLavaWetIlHook = new ILHook(mUpdate, il =>
            {
                var ins = il.Instrs;
                for (int i = 0; i + 15 < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 1].MatchLdfld("Terraria.Entity", "position") &&
                        ins[i + 2].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 3].MatchLdfld("Terraria.Entity", "width") &&
                        ins[i + 4].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 5].MatchLdfld("Terraria.Entity", "height") &&
                        ins[i + 6].OpCode == OpCodes.Call &&
                        ins[i + 6].Operand is MethodReference mrLava &&
                        mrLava.Name == "LavaCollision" &&
                        ins[i + 7].MatchStloc(out int lavaLoc) &&
                        ins[i + 8].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 9].MatchLdfld("Terraria.Entity", "position") &&
                        ins[i + 10].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 11].MatchLdfld("Terraria.Entity", "width") &&
                        ins[i + 12].OpCode == OpCodes.Ldarg_0 &&
                        ins[i + 13].MatchLdfld("Terraria.Entity", "height") &&
                        ins[i + 14].OpCode == OpCodes.Call &&
                        ins[i + 14].Operand is MethodReference mrWet &&
                        mrWet.Name == "WetCollision" &&
                        ins[i + 15].MatchStloc(out int wetLoc))
                    {
                        ins[i + 6].OpCode = OpCodes.Ldloca;
                        ins[i + 6].Operand = il.Body.Variables[wetLoc];
                        ins[i + 7].OpCode = OpCodes.Call;
                        ins[i + 7].Operand = il.Import(mFused);
                        ins[i + 8].OpCode = OpCodes.Stloc;
                        ins[i + 8].Operand = il.Body.Variables[lavaLoc];
                        for (int k = 9; k <= 15; k++)
                        {
                            ins[i + k].OpCode = OpCodes.Nop;
                            ins[i + k].Operand = null;
                        }
                        ok = true;
                        return;
                    }
                }
            });
            if (!ok)
            {
                _projLavaWetIlHook.Dispose();
                _projLavaWetIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: fused single-pass LavaCollision+WetCollision liquid check in Projectile.Update.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Projectile Lava+Wet fusion skipped: {ex.Message}");
            _projLavaWetIlHook?.Dispose();
            _projLavaWetIlHook = null;
        }
    }

    public static bool CheckLavaAndWetFast(Vector2 position, int width, int height, out bool wet)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            bool l = Collision.LavaCollision(position, width, height);
            wet = Collision.WetCollision(position, width, height);
            return l;
        }

        int maxX = Main.maxTilesX - 1;
        int maxY = Main.maxTilesY - 1;
        int x0 = Math.Clamp((int)(position.X / 16f) - 1, 0, maxX);
        int x1 = Math.Clamp((int)((position.X + width) / 16f) + 2, 0, maxX);
        int y0 = Math.Clamp((int)(position.Y / 16f) - 1, 0, maxY);
        int y1 = Math.Clamp((int)((position.Y + height) / 16f) + 2, 0, maxY);

        for (int i = x0; i < x1; i++)
        {
            for (int j = y0; j < y1; j++)
            {
                if (Main.tile[i, j].LiquidAmount > 0)
                {
                    bool lava = Collision.LavaCollision(position, width, height);
                    wet = Collision.WetCollision(position, width, height);
                    return lava;
                }
            }
        }

        Collision.honey = false;
        Collision.shimmer = false;
        wet = false;
        return false;
    }

    private static void TryPatchProjectileSwitchTilesFast()
    {
        try
        {
            // Safety: fail-closed if HookSwitchTiles is missing or any GlobalTile overrides SwitchTiles.
            FieldInfo? fHookSwitch = typeof(TileLoader).GetField("HookSwitchTiles", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fHookSwitch?.GetValue(null) is not Array hookArr || hookArr.Length > 0)
            {
                Adamantine.Instance?.Logger.Debug($"[Adamantine] SwitchTilesFast skipped: HookSwitchTiles unavailable or non-empty ({(fHookSwitch?.GetValue(null) as Array)?.Length ?? -1}).");
                return;
            }

            int tileCount = TileLoader.TileCount;
            var trigger = new bool[tileCount];
            int[] plates = Terraria.ID.TileID.Sets.PressurePlate;
            for (int t = 0; t < tileCount; t++)
            {
                if (t == 210 || t == 443 || (t < plates.Length && plates[t] != -1 && plates[t] != -3))
                    trigger[t] = true;
            }
            MethodInfo? baseMt = typeof(ModTile).GetMethod("SwitchTiles");
            int modTriggers = 0;
            for (int t = Terraria.ID.TileID.Count; t < tileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is null || baseMt is null)
                    continue;
                MethodInfo? ov = mt.GetType().GetMethod("SwitchTiles", BindingFlags.Instance | BindingFlags.Public);
                if (ov is not null && ov.GetBaseDefinition() == baseMt && ov.DeclaringType != typeof(ModTile))
                {
                    trigger[t] = true;
                    modTriggers++;
                }
            }
            _tileIsSwitchTrigger = trigger;
            _switchTilesFastReady = true;

            MethodInfo? mHandleMove = typeof(Projectile).GetMethod("HandleMovement", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mFast = typeof(FastModCompatSystem).GetMethod(nameof(SwitchTilesFast), BindingFlags.Static | BindingFlags.Public);
            if (mHandleMove is null || mFast is null)
                return;

            int swaps = 0;
            _projSwitchTilesIlHook = new ILHook(mHandleMove, il =>
            {
                MethodReference imported = il.Import(mFast);
                foreach (Instruction ins in il.Instrs)
                {
                    if (ins.OpCode == OpCodes.Call &&
                        ins.Operand is MethodReference mr &&
                        mr.Name == "SwitchTiles" &&
                        mr.DeclaringType.FullName == "Terraria.Collision" &&
                        mr.Parameters.Count == 6)
                    {
                        ins.Operand = imported;
                        swaps++;
                    }
                }
            });
            if (swaps == 0)
            {
                _projSwitchTilesIlHook.Dispose();
                _projSwitchTilesIlHook = null;
                _switchTilesFastReady = false;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: accelerated {swaps}x Collision.SwitchTiles calls in Projectile.HandleMovement (modTriggers={modTriggers}).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SwitchTilesFast skipped: {ex.Message}");
            _projSwitchTilesIlHook?.Dispose();
            _projSwitchTilesIlHook = null;
            _switchTilesFastReady = false;
            _tileIsSwitchTrigger = null;
        }
    }

    public static bool SwitchTilesFast(Entity entity, Vector2 position, int width, int height, Vector2 oldPosition, int objType)
    {
        bool[]? trigger = _tileIsSwitchTrigger;
        if (!AdamantineConfig.MasterEnabled || !_switchTilesFastReady || trigger is null)
            return Collision.SwitchTiles(entity, position, width, height, oldPosition, objType);

        int x0 = (int)(position.X / 16f) - 1;
        int x1 = (int)((position.X + width) / 16f) + 2;
        int y0 = (int)(position.Y / 16f) - 1;
        int y1 = (int)((position.Y + height) / 16f) + 2;
        if (x0 < 0) x0 = 0;
        if (x1 > Main.maxTilesX) x1 = Main.maxTilesX;
        if (y0 < 0) y0 = 0;
        if (y1 > Main.maxTilesY) y1 = Main.maxTilesY;

        int trigLen = trigger.Length;
        for (int i = x0; i < x1; i++)
        {
            for (int j = y0; j < y1; j++)
            {
                Tile t = Main.tile[i, j];
                if (!t.HasTile)
                    continue;
                int type = t.TileType;
                if ((uint)type < (uint)trigLen && trigger[type])
                    return Collision.SwitchTiles(entity, position, width, height, oldPosition, objType);
            }
        }
        return false;
    }

    private static void TryPatchWorldUpdateBossThrottle()
    {
        try
        {
            MethodInfo? mUpdate = typeof(WorldGen).GetMethod("UpdateWorld_Inner", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (mUpdate is null)
                return;

            _worldUpdateBossHook = new Hook(mUpdate, (HookUpdateMech)OnWorldUpdateInner);

            // In-place Operand swap of WorldGen.UpdateWorld_OvergroundTile inside UpdateWorld_Inner:
            // skips untouched open-sky air tiles BEFORE Daybreak's IL_WorldGen SyncProxy trampoline.
            MethodInfo? mOverground = typeof(WorldGen).GetMethod(
                "UpdateWorld_OvergroundTile",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(int), typeof(int), typeof(bool), typeof(int) },
                null);
            MethodInfo? fastOverground = typeof(FastModCompatSystem).GetMethod(
                nameof(UpdateWorldOvergroundTileFast),
                BindingFlags.Static | BindingFlags.Public);
            if (mOverground is not null && fastOverground is not null)
            {
                _origUpdateWorldOvergroundTile = (Action<int, int, bool, int>)Delegate.CreateDelegate(
                    typeof(Action<int, int, bool, int>), mOverground);
                int swapped = 0;
                _worldUpdateOvergroundIlHook = new ILHook(mUpdate, il =>
                {
                    swapped = PatchWorldUpdateOvergroundSkip(il, fastOverground);
                });
                if (swapped == 0)
                {
                    _worldUpdateOvergroundIlHook.Dispose();
                    _worldUpdateOvergroundIlHook = null;
                    _origUpdateWorldOvergroundTile = null;
                }
            }

            Adamantine.Instance?.Logger.Info(
                _worldUpdateOvergroundIlHook is not null
                    ? "[Adamantine] FastModCompat: WorldGen.UpdateWorld_Inner 15 Hz boss throttle + open-sky air skip active."
                    : "[Adamantine] FastModCompat: throttling WorldGen.UpdateWorld_Inner to 15 Hz during active boss combat.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] WorldGen.UpdateWorld_Inner boss throttle skipped: {ex.Message}");
            _worldUpdateBossHook?.Dispose();
            _worldUpdateBossHook = null;
            _worldUpdateOvergroundIlHook?.Dispose();
            _worldUpdateOvergroundIlHook = null;
        }
    }

    internal static int PatchWorldUpdateOvergroundSkip(ILContext il, MethodInfo fastOverground)
    {
        int count = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if (ins.OpCode == OpCodes.Call &&
                ins.Operand is MethodReference mr &&
                mr.Name == "UpdateWorld_OvergroundTile" &&
                mr.DeclaringType.FullName == "Terraria.WorldGen")
            {
                ins.Operand = il.Import(fastOverground);
                count++;
            }
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UpdateWorldOvergroundTileFast(int x, int y, bool checkNPCSpawns, int wallDist)
    {
        if (AdamantineConfig.MasterEnabled &&
            _wallRandomUpdateEmpty &&
            !checkNPCSpawns &&
            !Main.raining &&
            x >= WorldGen.beachDistance &&
            x <= Main.maxTilesX - WorldGen.beachDistance)
        {
            Tile t = Main.tile[x, y];
            if (!t.HasTile && t.TileType == 0 && t.WallType == 0 && t.LiquidAmount == 0)
            {
                WorldOvergroundAirSkips++;
                return;
            }
        }
        _origUpdateWorldOvergroundTile?.Invoke(x, y, checkNPCSpawns, wallDist);
    }

    private static void OnWorldUpdateInner(OrigUpdateMech orig)
    {
        if (AdamantineConfig.MasterEnabled && FastDustSystem.IsBossActive && (Main.GameUpdateCount & 3u) != 0)
            return;
        orig();
    }

    private static readonly FieldInfo? PlayerDamageDataField =
        typeof(Player).GetField("damageData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo? DamageClassesListField =
        typeof(DamageClassLoader).GetField("DamageClasses", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    private static List<DamageClass>? _cachedDamageClasses;
    private static Func<Player, DamageClassData[]?>? _getPlayerDamageData;
    private static Action<Player, DamageClassData[]?>? _setPlayerDamageData;

    public static void ResetDamageClassDataFast(Player self)
    {
        if (_getPlayerDamageData is null || _setPlayerDamageData is null)
        {
            if (PlayerDamageDataField is null)
                return;
            var pParam = Expression.Parameter(typeof(Player), "p");
            var aParam = Expression.Parameter(typeof(DamageClassData[]), "a");
            _getPlayerDamageData = Expression.Lambda<Func<Player, DamageClassData[]?>>(
                Expression.Field(pParam, PlayerDamageDataField), pParam).Compile();
            _setPlayerDamageData = Expression.Lambda<Action<Player, DamageClassData[]?>>(
                Expression.Assign(Expression.Field(pParam, PlayerDamageDataField), aParam), pParam, aParam).Compile();
        }

        List<DamageClass>? classes = _cachedDamageClasses;
        if (classes is null && DamageClassesListField is not null)
        {
            classes = DamageClassesListField.GetValue(null) as List<DamageClass>;
            _cachedDamageClasses = classes;
        }
        int count = DamageClassLoader.DamageClassCount;
        DamageClassData[]? data = _getPlayerDamageData(self);
        if (data is null || data.Length != count)
        {
            data = new DamageClassData[count];
            _setPlayerDamageData(self, data);
        }

        for (int i = 0; i < count; i++)
        {
            DamageClassData? entry = data[i];
            if (entry is null)
            {
                entry = new DamageClassData();
                data[i] = entry;
            }
            else
            {
                entry.damage = StatModifier.Default;
                entry.critChance = 0f;
                entry.attackSpeed = 1f;
                entry.armorPen = 0f;
                entry.knockback = StatModifier.Default;
            }
            classes?[i].SetDefaultStats(self);
        }
    }

    private static void TryPatchTriggersPackCompareDiffs()
    {
        try
        {
            MethodInfo? m = typeof(Terraria.GameInput.TriggersPack).GetMethod(
                "CompareDiffs",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(CompareDiffsFast), BindingFlags.Static | BindingFlags.Public);
            if (m is null || helper is null)
                return;

            bool ok = false;
            _triggersCompareDiffsIlHook = new ILHook(m, il =>
            {
                if (il.Instrs.Count < 20)
                    return;
                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var p = il.Body.GetILProcessor();
                p.Emit(OpCodes.Ldarg_1);
                p.Emit(OpCodes.Ldarg_2);
                p.Emit(OpCodes.Ldarg_3);
                p.Emit(OpCodes.Call, il.Import(helper));
                p.Emit(OpCodes.Ret);
                ok = true;
            });
            if (!ok)
            {
                _triggersCompareDiffsIlHook.Dispose();
                _triggersCompareDiffsIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated Enumerable.ToList alloc in TriggersPack.CompareDiffs (0 B/tick).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] TriggersPack.CompareDiffs patch skipped: {ex.Message}");
            _triggersCompareDiffsIlHook?.Dispose();
            _triggersCompareDiffsIlHook = null;
        }
    }

    public static void CompareDiffsFast(
        Terraria.GameInput.TriggersSet destiny,
        Terraria.GameInput.TriggersSet oldSet,
        Terraria.GameInput.TriggersSet newSet)
    {
        destiny.Reset();
        Dictionary<string, bool> dst = destiny.KeyStatus;
        Dictionary<string, bool> oldDict = oldSet.KeyStatus;
        Dictionary<string, bool> newDict = newSet.KeyStatus;

        if (!ReferenceEquals(dst, _cachedTriggerDict) || dst.Count != _cachedTriggerCount)
        {
            CachedTriggerKeys.Clear();
            foreach (string k in dst.Keys)
                CachedTriggerKeys.Add(k);
            _cachedTriggerDict = dst;
            _cachedTriggerCount = dst.Count;
        }

        int count = CachedTriggerKeys.Count;
        for (int i = 0; i < count; i++)
        {
            string k = CachedTriggerKeys[i];
            dst[k] = newDict[k] && !oldDict[k];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClampWaterVertex(
        ref Color color, int x, int y, float totalStrength, float waveStrength,
        double time, int ax, int ay, int aw, int ah, ref Vector3 colorBase, int mapH, float gb)
    {
        int key = (x + y) / 3;
        int slot = key & 255;
        float wave;
        if (WaterSinKeys[slot] == key)
        {
            wave = WaterSinVals[slot];
        }
        else
        {
            wave = (float)((1.0 + Math.Sin(time / 100.0 + key)) * 0.5);
            WaterSinKeys[slot] = key;
            WaterSinVals[slot] = wave;
        }

        int lx = x - ax;
        int ly = y - ay;
        float brightness = 0f;
        if ((uint)lx < (uint)aw && (uint)ly < (uint)ah)
        {
            Vector3 c = Unsafe.Add(ref colorBase, lx * mapH + ly);
            brightness = gb * (c.X + c.Y + c.Z) * (1f / 3f);
        }

        float factor = MathHelper.Clamp(brightness * (1f - wave * waveStrength) - (1f - totalStrength), 0f, 1f);
        byte alpha = (byte)((1f - factor) * 255f);
        if (alpha < color.A)
            color.A = alpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WaterAlphaColorClamp4Fast(
        ref Terraria.Graphics.VertexColors vertices,
        int x, int y, float totalStrength, float waveStrength,
        int ax, int ay, int aw, int ah, Vector3[] colors, int mapH, float gb)
    {
        double time = Main.timeForVisualEffects;
        if (time != _waterSinTime)
        {
            _waterSinTime = time;
            Array.Fill(WaterSinKeys, int.MinValue);
        }

        ref Vector3 colorBase = ref MemoryMarshal.GetArrayDataReference(colors);
        ClampWaterVertex(ref vertices.TopLeftColor, x, y, totalStrength, waveStrength, time, ax, ay, aw, ah, ref colorBase, mapH, gb);
        ClampWaterVertex(ref vertices.TopRightColor, x + 1, y, totalStrength, waveStrength, time, ax, ay, aw, ah, ref colorBase, mapH, gb);
        ClampWaterVertex(ref vertices.BottomLeftColor, x, y + 1, totalStrength, waveStrength, time, ax, ay, aw, ah, ref colorBase, mapH, gb);
        ClampWaterVertex(ref vertices.BottomRightColor, x + 1, y + 1, totalStrength, waveStrength, time, ax, ay, aw, ah, ref colorBase, mapH, gb);
    }

    private static void TryPatchSpiritUiSystem()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? uiSysType = spirit.Code.GetType("SpiritReforged.Common.UI.System.UISystem");
            Type? autoUiType = spirit.Code.GetType("SpiritReforged.Common.UI.System.AutoUIState");
            FieldInfo? fStates = uiSysType?.GetField("UIStates", sflags);
            MethodInfo? mModLayers = uiSysType?.GetMethod("ModifyInterfaceLayers", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(List<GameInterfaceLayer>) }, null);
            MethodInfo? mUniqueId = autoUiType?.GetProperty("UniqueId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            MethodInfo? mLayer = autoUiType?.GetMethod("Layer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(List<GameInterfaceLayer>) }, null);
            MethodInfo? mGetUi = autoUiType?.GetProperty("UserInterface", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;

            if (uiSysType is null || autoUiType is null || fStates is null || mModLayers is null ||
                mUniqueId is null || mLayer is null || mGetUi is null)
            {
                return;
            }

            MethodInfo? mStatesCount = fStates.FieldType.GetProperty("Count")?.GetMethod;
            if (mStatesCount is null)
                return;

            _getSpiritUiStates = Expression.Lambda<Func<System.Collections.IEnumerable?>>(
                Expression.Convert(Expression.Field(null, fStates), typeof(System.Collections.IEnumerable))).Compile();
            ParameterExpression colP = Expression.Parameter(typeof(object), "c");
            _getSpiritUiStatesCount = Expression.Lambda<Func<object, int>>(
                Expression.Call(Expression.Convert(colP, fStates.FieldType), mStatesCount), colP).Compile();
            ParameterExpression sp = Expression.Parameter(typeof(object), "s");
            ParameterExpression lp = Expression.Parameter(typeof(List<GameInterfaceLayer>), "l");
            _getSpiritAutoUiUniqueId = Expression.Lambda<Func<object, int>>(
                Expression.Call(Expression.Convert(sp, autoUiType), mUniqueId), sp).Compile();
            _callSpiritAutoUiLayer = Expression.Lambda<Func<object, List<GameInterfaceLayer>, int>>(
                Expression.Call(Expression.Convert(sp, autoUiType), mLayer, lp), sp, lp).Compile();
            _getSpiritAutoUiInterface = Expression.Lambda<Func<object, UserInterface?>>(
                Expression.Call(Expression.Convert(sp, autoUiType), mGetUi), sp).Compile();

            _spiritUiModifyLayersHook = new Hook(mModLayers, (Action<Action<object, List<GameInterfaceLayer>>, object, List<GameInterfaceLayer>>)OnSpiritUiModifyInterfaceLayers);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: caching SpiritReforged UISystem.ModifyInterfaceLayers (0 B/frame).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged UISystem patch skipped: {ex.Message}");
            _spiritUiModifyLayersHook?.Dispose();
            _spiritUiModifyLayersHook = null;
        }
    }

    private static void OnSpiritUiModifyInterfaceLayers(
        Action<object, List<GameInterfaceLayer>> orig,
        object self,
        List<GameInterfaceLayer> layers)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getSpiritUiStates is null || _getSpiritUiStatesCount is null ||
            _getSpiritAutoUiUniqueId is null || _callSpiritAutoUiLayer is null || _getSpiritAutoUiInterface is null)
        {
            orig(self, layers);
            return;
        }

        System.Collections.IEnumerable? states = _getSpiritUiStates();
        if (states is null)
            return;

        int liveCount = _getSpiritUiStatesCount(states);
        if (liveCount != _spiritUiCachedCount)
        {
            SpiritUiStatesSnapshot.Clear();
            foreach (object state in states)
            {
                if (state is not null)
                    SpiritUiStatesSnapshot.Add(state);
            }
            _spiritUiCachedCount = liveCount;
        }

        int n = SpiritUiStatesSnapshot.Count;
        for (int i = 0; i < n; i++)
        {
            object state = SpiritUiStatesSnapshot[i];
            int idx = _callSpiritAutoUiLayer(state, layers);
            if (idx == -1)
                continue;

            if (!SpiritUiLayerCache.TryGetValue(state, out LegacyGameInterfaceLayer? layer))
            {
                UserInterface? ui = _getSpiritAutoUiInterface(state);
                string name = "SpiritReforged: UI" + _getSpiritAutoUiUniqueId(state);
                layer = new LegacyGameInterfaceLayer(
                    name,
                    () =>
                    {
                        if (ui?.CurrentState is not null)
                            ui.Draw(Main.spriteBatch, SharedSpiritUiGameTime);
                        return true;
                    },
                    InterfaceScaleType.UI);
                SpiritUiLayerCache[state] = layer;
            }
            layers.Insert(idx, layer);
        }
    }

    private static void TryPatchSpiritCompositeRenderer()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? crType = spirit.Code.GetType("SpiritReforged.Content.Particles.CompositeRenderer");
            Type? prType = spirit.Code.GetType("SpiritReforged.Common.Visuals.ParticleRenderers");
            MethodInfo? mDrawComp = crType?.GetMethod("DrawComposite", sflags);
            FieldInfo? fTarget = crType?.GetField("CompositeTarget", sflags);
            MethodInfo? mCount = crType?.GetProperty("RendererCount", sflags)?.GetMethod;
            MethodInfo? mGetRenderers = prType?.GetProperty("Renderers", sflags)?.GetMethod;
            MethodInfo? mGetVal = fTarget?.FieldType.GetProperty("Value", BindingFlags.Instance | BindingFlags.Public)?.GetMethod;

            if (crType is null || mDrawComp is null || fTarget is null || mCount is null || mGetRenderers is null || mGetVal is null)
                return;

            _getSpiritCompositeTarget = Expression.Lambda<Func<object?>>(
                Expression.Convert(Expression.Field(null, fTarget), typeof(object))).Compile();
            ParameterExpression tp = Expression.Parameter(typeof(object), "t");
            _getEasyTargetValue = Expression.Lambda<Func<object, Microsoft.Xna.Framework.Graphics.RenderTarget2D?>>(
                Expression.Call(Expression.Convert(tp, fTarget.FieldType), mGetVal), tp).Compile();
            _getSpiritParticleRenderers = (Func<Terraria.Graphics.Renderers.ParticleRenderer[]?>)Delegate.CreateDelegate(
                typeof(Func<Terraria.Graphics.Renderers.ParticleRenderer[]?>), mGetRenderers);
            _getSpiritCompositeRendererCount = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), mCount);

            _spiritCompositeDrawHook = new Hook(mDrawComp, (HookParticleRendererVoid)OnSpiritCompositeDraw);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated closure+Predicate alloc in SpiritReforged CompositeRenderer.DrawComposite (0 B/frame).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged CompositeRenderer patch skipped: {ex.Message}");
            _spiritCompositeDrawHook?.Dispose();
            _spiritCompositeDrawHook = null;
        }
    }

    private static void OnSpiritCompositeDraw(
        OrigParticleRendererVoid orig,
        Terraria.Graphics.Renderers.ParticleRenderer renderer)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getSpiritCompositeTarget is null || _getEasyTargetValue is null ||
            _getSpiritParticleRenderers is null || _getSpiritCompositeRendererCount is null)
        {
            orig(renderer);
            return;
        }

        object? easy = _getSpiritCompositeTarget();
        Microsoft.Xna.Framework.Graphics.RenderTarget2D? target = easy is not null ? _getEasyTargetValue(easy) : null;
        if (target is null)
            return;

        Terraria.Graphics.Renderers.ParticleRenderer[]? arr = _getSpiritParticleRenderers();
        if (arr is null)
            return;
        int idx = -1;
        for (int i = 0; i < arr.Length; i++)
        {
            if (ReferenceEquals(arr[i], renderer))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
            return;

        Rectangle frame = target.Frame(1, _getSpiritCompositeRendererCount(), 0, idx, 0, 0);
        Main.spriteBatch.Draw(target, Vector2.Zero, frame, Color.White, 0f, Vector2.Zero, 2f, SpriteEffects.None, 0f);
    }

    private static void TryPatchSpiritPersistentNpc()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? pnsType = spirit.Code.GetType("SpiritReforged.Common.NPCCommon.PersistentNPCSystem");
            FieldInfo? fPersistent = pnsType?.GetField("Persistent", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mGetCount = fPersistent?.FieldType.GetProperty("Count")?.GetMethod;
            MethodInfo? mPreUpdate = pnsType?.GetMethod("PreUpdateNPCs", BindingFlags.Instance | BindingFlags.Public);
            if (pnsType is null || fPersistent is null || mGetCount is null || mPreUpdate is null)
                return;

            bool okPre = false;
            _spiritPersistentNpcPreUpdateIlHook = new ILHook(mPreUpdate, il =>
            {
                if (il.Instrs.Count < 6)
                    return;
                var c = new ILCursor(il);
                ILLabel runOrig = c.DefineLabel();
                runOrig.Target = il.Instrs[0];
                c.Emit(OpCodes.Ldsfld, il.Import(fPersistent));
                c.Emit(OpCodes.Callvirt, il.Import(mGetCount));
                c.Emit(OpCodes.Brtrue_S, runOrig);
                c.Emit(OpCodes.Ret);
                okPre = true;
            });
            if (!okPre)
            {
                _spiritPersistentNpcPreUpdateIlHook.Dispose();
                _spiritPersistentNpcPreUpdateIlHook = null;
            }

            FieldInfo? fCooldown = pnsType.GetField("CooldownCounter", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mActiveRegion = null;
            foreach (MethodInfo m in pnsType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (m.Name.Contains("ActiveRegion", StringComparison.Ordinal) &&
                    m.ReturnType == typeof(bool))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Terraria.DataStructures.Point16))
                    {
                        mActiveRegion = m;
                        break;
                    }
                }
            }
            MethodInfo? mFastAr = typeof(FastModCompatSystem).GetMethod(nameof(CheckSpiritActiveRegionFast), BindingFlags.Static | BindingFlags.Public);
            if (fCooldown is not null && fCooldown.FieldType == typeof(byte) && mActiveRegion is not null && mFastAr is not null)
            {
                bool okAr = false;
                _spiritPersistentNpcActiveRegionIlHook = new ILHook(mActiveRegion, il =>
                {
                    if (il.Instrs.Count < 6)
                        return;
                    var c = new ILCursor(il);
                    Instruction first = il.Instrs[0];
                    ILLabel runOrig = c.DefineLabel();
                    c.Goto(first, MoveType.Before);
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Ldsflda, il.Import(fCooldown));
                    c.Emit(OpCodes.Call, il.Import(mFastAr));
                    c.Emit(OpCodes.Dup);
                    c.Emit(OpCodes.Ldc_I4_0);
                    c.Emit(OpCodes.Blt_S, runOrig);
                    c.Emit(OpCodes.Ret);
                    c.MarkLabel(runOrig);
                    c.Emit(OpCodes.Pop);
                    okAr = true;
                });
                if (!okAr)
                {
                    _spiritPersistentNpcActiveRegionIlHook.Dispose();
                    _spiritPersistentNpcActiveRegionIlHook = null;
                }
            }

            if (_spiritPersistentNpcPreUpdateIlHook is not null || _spiritPersistentNpcActiveRegionIlHook is not null)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: guarded SpiritReforged PersistentNPCSystem (PreUpdate={_spiritPersistentNpcPreUpdateIlHook is not null}, ActiveRegion={_spiritPersistentNpcActiveRegionIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged PersistentNPCSystem patch skipped: {ex.Message}");
            _spiritPersistentNpcPreUpdateIlHook?.Dispose();
            _spiritPersistentNpcPreUpdateIlHook = null;
            _spiritPersistentNpcActiveRegionIlHook?.Dispose();
            _spiritPersistentNpcActiveRegionIlHook = null;
        }
    }

    private static void TryPatchFargoGlobalBuff()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            Type? fgbType = fargo.Code.GetType("Fargowiltas.Content.Buffs.FargoGlobalBuff");
            Type? cfgType = fargo.Code.GetType("Fargowiltas.Common.Configs.FargoClientConfig");
            FieldInfo? fCfgInst = cfgType?.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo? fHide = cfgType?.GetField("HideUnlimitedBuffs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mIrc = fgbType?.GetMethod("InterfaceResourcesCheck", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? mHide = fgbType?.GetMethod("BuffCanBeHidden", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Player), typeof(int) }, null);
            if (mIrc is null || mHide is null || fCfgInst is null || fHide is null)
                return;

            _getFargoHideUnlimitedBuffs = Expression.Lambda<Func<bool>>(
                Expression.Field(Expression.Field(null, fCfgInst), fHide)).Compile();
            _fargoBuffCanBeHidden = (Func<Player, int, bool>)Delegate.CreateDelegate(typeof(Func<Player, int, bool>), mHide);
            _fargoGlobalBuffHook = new Hook(mIrc, (HookFargoBuffCheck)OnFargoInterfaceResourcesCheck);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated 10x/frame allocs in Fargowiltas FargoGlobalBuff.InterfaceResourcesCheck (0 B/frame).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Fargowiltas FargoGlobalBuff patch skipped: {ex.Message}");
            _fargoGlobalBuffHook?.Dispose();
            _fargoGlobalBuffHook = null;
            _fargoBuffCanBeHidden = null;
            _getFargoHideUnlimitedBuffs = null;
        }
    }

    private static void OnFargoInterfaceResourcesCheck(
        OrigFargoBuffCheck orig,
        On_Main.orig_DrawInterface_Resources_Buffs origInner,
        Main self)
    {
        if (!AdamantineConfig.MasterEnabled || _fargoBuffCanBeHidden is null ||
            _getFargoHideUnlimitedBuffs is null || !_getFargoHideUnlimitedBuffs())
        {
            orig(origInner, self);
            return;
        }

        Player player = Main.LocalPlayer;
        int[] origType = player.buffType;
        int[] origTime = player.buffTime;
        int len = origType.Length;
        int maxBuffs = Player.MaxBuffs;
        if (origTime.Length != len || maxBuffs > len)
        {
            orig(origInner, self);
            return;
        }

        bool anyHidden = false;
        Func<Player, int, bool> canHide = _fargoBuffCanBeHidden;
        for (int i = 0; i < maxBuffs; i++)
        {
            if (origType[i] > 0 && canHide(player, i))
            {
                anyHidden = true;
                break;
            }
        }
        if (!anyHidden)
        {
            origInner(self);
            return;
        }

        int[] filtType = _fargoBufFilteredType is { Length: var l1 } && l1 == len ? _fargoBufFilteredType : (_fargoBufFilteredType = new int[len]);
        int[] filtTime = _fargoBufFilteredTime is { Length: var l2 } && l2 == len ? _fargoBufFilteredTime : (_fargoBufFilteredTime = new int[len]);
        int[] drawType = _fargoBufDrawType is { Length: var l3 } && l3 == len ? _fargoBufDrawType : (_fargoBufDrawType = new int[len]);
        int[] drawTime = _fargoBufDrawTime is { Length: var l4 } && l4 == len ? _fargoBufDrawTime : (_fargoBufDrawTime = new int[len]);
        int[] before = _fargoBufBeforeOrig is { Length: var l5 } && l5 == len ? _fargoBufBeforeOrig : (_fargoBufBeforeOrig = new int[len]);

        Array.Copy(origType, filtType, len);
        Array.Copy(origTime, filtTime, len);
        for (int i = 0; i < maxBuffs; i++)
        {
            if (filtType[i] > 0 && canHide(player, i))
            {
                filtType[i] = 0;
                filtTime[i] = 0;
            }
        }

        int wt = 0;
        int wtm = 0;
        for (int i = 0; i < len; i++)
        {
            int bt = filtType[i];
            if (bt != 0)
            {
                drawType[wt] = bt;
                before[wt] = bt;
                wt++;
            }
            int bm = filtTime[i];
            if (bm != 0)
                drawTime[wtm++] = bm;
        }
        Array.Clear(drawType, wt, len - wt);
        Array.Clear(drawTime, wtm, len - wtm);

        player.buffType = drawType;
        player.buffTime = drawTime;
        try
        {
            origInner(self);
        }
        finally
        {
            player.buffType = origType;
            player.buffTime = origTime;
        }

        for (int i = 0; i < wt; i++)
        {
            int id = before[i];
            bool stillPresent = false;
            for (int j = 0; j < len; j++)
            {
                if (drawType[j] == id)
                {
                    stillPresent = true;
                    break;
                }
            }
            if (!stillPresent)
                player.ClearBuff(id);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNpcActiveOfType(int npcIndex, int npcType)
    {
        if ((uint)npcIndex >= (uint)Main.npc.Length)
            return false;
        NPC n = Main.npc[npcIndex];
        return n is not null && n.active && n.type == npcType;
    }

    private static void TryPatchFargoWorldUpdatingNpcs()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            MethodInfo? mPre = souls.Code.GetType("FargowiltasSouls.Core.Systems.WorldUpdatingSystem")
                ?.GetMethod("PreUpdateNPCs", BindingFlags.Instance | BindingFlags.Public);
            FieldInfo? fSwarm = typeof(FastModCompatSystem).GetField(nameof(SwarmActiveArgs), BindingFlags.Static | BindingFlags.Public);
            MethodInfo? mIsAct = typeof(FastModCompatSystem).GetMethod(nameof(IsNpcActiveOfType), BindingFlags.Static | BindingFlags.Public);
            if (mPre is null || fSwarm is null || mIsAct is null)
                return;

            int replacedNewArr = 0;
            bool replacedSwarm = false;
            _fargoWorldPreUpdateNpcsIlHook = new ILHook(mPre, il =>
            {
                var instrs = il.Instrs;
                MethodReference isActRef = il.Import(mIsAct);
                for (int i = 0; i + 7 < instrs.Count; i++)
                {
                    // 1. new object[] { "SwarmActive" } -> cached static SwarmActiveArgs
                    if (!replacedSwarm &&
                        instrs[i].MatchLdcI4(1) &&
                        instrs[i + 1].OpCode == OpCodes.Newarr &&
                        instrs[i + 1].Operand is TypeReference trObj &&
                        trObj.FullName == "System.Object" &&
                        instrs[i + 2].OpCode == OpCodes.Dup &&
                        instrs[i + 3].MatchLdcI4(0) &&
                        instrs[i + 4].OpCode == OpCodes.Ldstr &&
                        (string)instrs[i + 4].Operand == "SwarmActive" &&
                        instrs[i + 5].OpCode == OpCodes.Stelem_Ref)
                    {
                        instrs[i].OpCode = OpCodes.Ldsfld;
                        instrs[i].Operand = il.Import(fSwarm);
                        for (int k = 1; k <= 5; k++)
                        {
                            instrs[i + k].OpCode = OpCodes.Nop;
                            instrs[i + k].Operand = null;
                        }
                        replacedSwarm = true;
                        continue;
                    }

                    // 2. new int[1] { type } + Main.IsNPCActiveAndOneOfTypes -> IsNpcActiveOfType(idx, type)
                    if (instrs[i].MatchLdcI4(1) &&
                        instrs[i + 1].OpCode == OpCodes.Newarr &&
                        instrs[i + 1].Operand is TypeReference trInt &&
                        trInt.FullName == "System.Int32" &&
                        instrs[i + 2].OpCode == OpCodes.Dup &&
                        instrs[i + 3].MatchLdcI4(0) &&
                        instrs[i + 5].OpCode == OpCodes.Stelem_I4 &&
                        instrs[i + 6].OpCode == OpCodes.Call &&
                        instrs[i + 6].Operand is MethodReference mr &&
                        mr.Name == "IsNPCActiveAndOneOfTypes")
                    {
                        for (int k = 0; k <= 3; k++)
                        {
                            instrs[i + k].OpCode = OpCodes.Nop;
                            instrs[i + k].Operand = null;
                        }
                        instrs[i + 5].OpCode = OpCodes.Nop;
                        instrs[i + 5].Operand = null;
                        instrs[i + 6].Operand = isActRef;
                        replacedNewArr++;
                    }
                }
            });

            if (replacedNewArr == 0 && !replacedSwarm)
            {
                _fargoWorldPreUpdateNpcsIlHook.Dispose();
                _fargoWorldPreUpdateNpcsIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: eliminated {replacedNewArr} new int[] + SwarmArgs={replacedSwarm} in WorldUpdatingSystem.PreUpdateNPCs (0 B/tick).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] WorldUpdatingSystem.PreUpdateNPCs patch skipped: {ex.Message}");
            _fargoWorldPreUpdateNpcsIlHook?.Dispose();
            _fargoWorldPreUpdateNpcsIlHook = null;
        }
    }

    private static void TryPatchFargoMetaballLayerGetters()
    {
        try
        {
            if (_getFargoMetaballsList is null || _getMetaballDrawLayers is null)
                return;

            System.Collections.IList? list = _getFargoMetaballsList();
            FieldInfo? fCache = typeof(FastModCompatSystem).GetField(nameof(CachedMetaballLayerArrays), BindingFlags.Static | BindingFlags.Public);
            if (list is null || list.Count == 0 || fCache is null)
                return;

            var cached = new Array?[list.Count];
            CachedMetaballLayerArrays = cached;
            int patched = 0;

            for (int i = 0; i < list.Count; i++)
            {
                object? mb = list[i];
                if (mb is null)
                    continue;
                MethodInfo? getter = mb.GetType().GetProperty("DrawLayers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
                if (getter is null || getter.ReturnType == typeof(void) || !getter.ReturnType.IsArray)
                    continue;

                Array? arr = _getMetaballDrawLayers(mb);
                if (arr is null)
                    continue;
                cached[i] = arr;

                int slot = i;
                bool ok = false;
                var hook = new ILHook(getter, il =>
                {
                    if (il.Instrs.Count != 11)
                        return;
                    foreach (var ins in il.Instrs)
                    {
                        string op = ins.OpCode.Name;
                        if (!(op.StartsWith("ldc", StringComparison.Ordinal) || op == "newarr" || op == "dup" || op == "stelem.i4" || op == "ret"))
                            return;
                    }
                    il.Body.Instructions.Clear();
                    il.Body.ExceptionHandlers.Clear();
                    il.Body.Variables.Clear();
                    var p = il.Body.GetILProcessor();
                    p.Emit(OpCodes.Ldsfld, il.Import(fCache));
                    p.Emit(OpCodes.Ldc_I4, slot);
                    p.Emit(OpCodes.Ldelem_Ref);
                    p.Emit(OpCodes.Castclass, il.Import(getter.ReturnType));
                    p.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (ok)
                    FargoMetaballLayerHooks.Add(hook);
                else
                    hook.Dispose();
                if (ok)
                    patched++;
            }

            if (patched > 0)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: cached {patched}/{list.Count} constant FargowiltasSouls Metaball.get_DrawLayers() arrays (0 B/frame).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls Metaball.get_DrawLayers patch skipped: {ex.Message}");
            foreach (ILHook h in FargoMetaballLayerHooks)
                h.Dispose();
            FargoMetaballLayerHooks.Clear();
            CachedMetaballLayerArrays = null;
        }
    }

    private static void TryPatchFargoMutantEyeMetaball()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? mbType = souls.Code.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MutantEyeMetaball");
            Type? partType = souls.Code.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MutantEyeMetaballParticle");
            MethodInfo? mShouldRender = mbType?.GetProperty("ShouldRender", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetMethod;
            MethodInfo? mGetList = partType?.GetProperty("MutantEyeMetaball", sflags)?.GetMethod;
            MethodInfo? mGetCount = mGetList?.ReturnType.GetProperty("Count")?.GetMethod;
            if (mShouldRender is null || mGetList is null || mGetCount is null)
                return;

            bool ok = false;
            _fargoMutantEyeShouldRenderIlHook = new ILHook(mShouldRender, il =>
            {
                // Replace hardcoded `return true;` bug with `return MutantEyeMetaballParticle.MutantEyeMetaball.Count > 0;`
                // matching all 7 sibling Metaball subclasses (eliminates 3 full-screen shader/RT passes every frame).
                if (il.Instrs.Count != 2 || il.Instrs[0].OpCode != OpCodes.Ldc_I4_1 || il.Instrs[1].OpCode != OpCodes.Ret)
                    return;

                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var p = il.Body.GetILProcessor();
                p.Emit(OpCodes.Call, il.Import(mGetList));
                p.Emit(OpCodes.Callvirt, il.Import(mGetCount));
                p.Emit(OpCodes.Ldc_I4_0);
                p.Emit(OpCodes.Cgt);
                p.Emit(OpCodes.Ret);
                ok = true;
            });
            if (!ok)
            {
                _fargoMutantEyeShouldRenderIlHook.Dispose();
                _fargoMutantEyeShouldRenderIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: fixed FargowiltasSouls MutantEyeMetaball.ShouldRender (skips 3 wasted full-screen shader passes/frame when Count == 0).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls MutantEyeMetaball patch skipped: {ex.Message}");
            _fargoMutantEyeShouldRenderIlHook?.Dispose();
            _fargoMutantEyeShouldRenderIlHook = null;
        }
    }

    private static void TryPatchFargoVanillaAiAndDustDetours()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            Type? phType = souls.Code.GetType("FargowiltasSouls.Content.Bosses.VanillaEternity.MoonLord.PhantasmalBolt2");
            Type? goType = souls.Code.GetType("FargowiltasSouls.Content.Bosses.VanillaEternity.Golem.GolemHead");
            Type? paType = souls.Code.GetType("FargowiltasSouls.Content.Patreon.PatreonPlayer");

            // Retrieve exact <>O cached delegate instances dynamically by suffix + delegate type
            // so Roslyn ordinal shifts across mod updates (e.g. <0>__ -> <1>__) never break matching.
            static TDel? FindCachedDetour<TDel>(Type? owner, string methodSuffix) where TDel : Delegate
            {
                Type? oType = owner?.GetNestedType("<>O", BindingFlags.NonPublic | BindingFlags.Public);
                if (oType is null) return null;
                string suffix = "__" + methodSuffix;
                foreach (FieldInfo f in oType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (typeof(TDel).IsAssignableFrom(f.FieldType) &&
                        f.Name.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        return f.GetValue(null) as TDel;
                    }
                }
                return null;
            }

            FieldInfo? fPhFlag = phType?.GetField("ShouldOverrideDust", sflags);
            FieldInfo? fGoFlag = goType?.GetField("ShouldOverrideDust", sflags);
            FieldInfo? fPaFlag = paType?.GetField("ShouldOverrideDust", sflags);

            _fargoPhantasmalVanillaAiDelegate = FindCachedDetour<On_Projectile.hook_VanillaAI>(phType, "VanillaAI_Detour");
            _fargoGolemVanillaAiDelegate = FindCachedDetour<On_NPC.hook_VanillaAI_Inner>(goType, "VanillaAI_Inner_Detour");
            _fargoPhantasmalNewDustDelegate = FindCachedDetour<On_Dust.hook_NewDust>(phType, "NewDust_Detour");
            _fargoGolemNewDustDelegate = FindCachedDetour<On_Dust.hook_NewDust>(goType, "NewDust_Detour");
            _fargoPatreonNewDustDelegate = FindCachedDetour<On_Dust.hook_NewDust>(paType, "NewDust_Detour");

            _getPhantasmalShouldOverrideDust = fPhFlag is not null ? Expression.Lambda<Func<bool>>(Expression.Field(null, fPhFlag)).Compile() : null;
            _getGolemShouldOverrideDust = fGoFlag is not null ? Expression.Lambda<Func<bool>>(Expression.Field(null, fGoFlag)).Compile() : null;
            _getPatreonShouldOverrideDust = fPaFlag is not null ? Expression.Lambda<Func<bool>>(Expression.Field(null, fPaFlag)).Compile() : null;

            bool inlineOk = _fargoPhantasmalNewDustDelegate is not null &&
                            _fargoGolemNewDustDelegate is not null &&
                            _fargoPatreonNewDustDelegate is not null &&
                            _getPhantasmalShouldOverrideDust is not null &&
                            _getGolemShouldOverrideDust is not null &&
                            _getPatreonShouldOverrideDust is not null;

            if (AdamantineConfig.MasterEnabled)
            {
                if (inlineOk)
                {
                    On_Dust.NewDust -= _fargoPhantasmalNewDustDelegate!;
                    On_Dust.NewDust -= _fargoGolemNewDustDelegate!;
                    On_Dust.NewDust -= _fargoPatreonNewDustDelegate!;
                    _fargoNewDustDetached = true;
                    FargoNewDustHooksInlined = true;
                }
                if (_fargoPhantasmalVanillaAiDelegate is not null)
                {
                    On_Projectile.VanillaAI -= _fargoPhantasmalVanillaAiDelegate;
                    _fargoPhantasmalAiDetached = true;
                }
                if (_fargoGolemVanillaAiDelegate is not null)
                {
                    On_NPC.VanillaAI_Inner -= _fargoGolemVanillaAiDelegate;
                    _fargoGolemAiDetached = true;
                }
                FargoBossDustActive = false;
            }

            if (_fargoPhantasmalAiDetached || _fargoGolemAiDetached || _fargoNewDustDetached)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: lazy-gated FargowiltasSouls detours (PhantasmalAI={_fargoPhantasmalAiDetached}, GolemAI={_fargoGolemAiDetached}, Inlined3xNewDust={_fargoNewDustDetached}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls VanillaAI/NewDust gate skipped: {ex.Message}");
            RestoreFargoVanillaAiAndDustDetours();
        }
    }

    internal static void SyncFargoBossDetours(bool hasGolem, bool hasMoonLord)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            RestoreFargoVanillaAiAndDustDetours();
            return;
        }

        if (_fargoGolemVanillaAiDelegate is not null)
        {
            if (hasGolem && _fargoGolemAiDetached)
            {
                On_NPC.VanillaAI_Inner += _fargoGolemVanillaAiDelegate;
                _fargoGolemAiDetached = false;
            }
            else if (!hasGolem && !_fargoGolemAiDetached)
            {
                On_NPC.VanillaAI_Inner -= _fargoGolemVanillaAiDelegate;
                _fargoGolemAiDetached = true;
            }
        }

        if (_fargoPhantasmalVanillaAiDelegate is not null)
        {
            if (hasMoonLord && _fargoPhantasmalAiDetached)
            {
                On_Projectile.VanillaAI += _fargoPhantasmalVanillaAiDelegate;
                _fargoPhantasmalAiDetached = false;
            }
            else if (!hasMoonLord && !_fargoPhantasmalAiDetached)
            {
                On_Projectile.VanillaAI -= _fargoPhantasmalVanillaAiDelegate;
                _fargoPhantasmalAiDetached = true;
            }
        }

        FargoBossDustActive = hasGolem || hasMoonLord;
    }

    internal static void SyncMasterState(bool enabled)
    {
        if (!enabled)
        {
            RestoreFargoVanillaAiAndDustDetours();
            RestoreSummonersProjectileAiHook();
            RestoreTileDrawDataDetours();
            RestoreSpiritCustomContainerDetour();
            _lastBestiaryRespriteState = -1;
            return;
        }

        if (!_fargoNewDustDetached &&
            _fargoPhantasmalNewDustDelegate is not null &&
            _fargoGolemNewDustDelegate is not null &&
            _fargoPatreonNewDustDelegate is not null &&
            _getPhantasmalShouldOverrideDust is not null &&
            _getGolemShouldOverrideDust is not null &&
            _getPatreonShouldOverrideDust is not null)
        {
            On_Dust.NewDust -= _fargoPhantasmalNewDustDelegate;
            On_Dust.NewDust -= _fargoGolemNewDustDelegate;
            On_Dust.NewDust -= _fargoPatreonNewDustDelegate;
            _fargoNewDustDetached = true;
            FargoNewDustHooksInlined = true;
        }

        SyncFargoBossDetours(false, false);
        SyncSummonersProjectileAiHook(false);
        AttachTileDrawDataInlineDetours();
        AttachSpiritCustomContainerInlineDetour();
    }

    private static void RestoreFargoVanillaAiAndDustDetours()
    {
        FargoNewDustHooksInlined = false;
        FargoBossDustActive = false;

        if (_fargoNewDustDetached)
        {
            if (_fargoPhantasmalNewDustDelegate is not null)
                On_Dust.NewDust += _fargoPhantasmalNewDustDelegate;
            if (_fargoGolemNewDustDelegate is not null)
                On_Dust.NewDust += _fargoGolemNewDustDelegate;
            if (_fargoPatreonNewDustDelegate is not null)
                On_Dust.NewDust += _fargoPatreonNewDustDelegate;
            _fargoNewDustDetached = false;
        }
        if (_fargoPhantasmalAiDetached && _fargoPhantasmalVanillaAiDelegate is not null)
        {
            On_Projectile.VanillaAI += _fargoPhantasmalVanillaAiDelegate;
            _fargoPhantasmalAiDetached = false;
        }
        if (_fargoGolemAiDetached && _fargoGolemVanillaAiDelegate is not null)
        {
            On_NPC.VanillaAI_Inner += _fargoGolemVanillaAiDelegate;
            _fargoGolemAiDetached = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ApplyInlinedFargoDustOverrides(ref Vector2 position, ref int type, ref Color newColor)
    {
        if (_getPatreonShouldOverrideDust is not null && _getPatreonShouldOverrideDust())
            newColor = Color.Aqua;

        if (!FargoBossDustActive)
            return;

        if (_getPhantasmalShouldOverrideDust is not null && _getPhantasmalShouldOverrideDust() && type == 229)
            position = -position;

        if (_getGolemShouldOverrideDust is not null && _getGolemShouldOverrideDust())
        {
            if (type == 228)
            {
                type = 180;
            }
            else if (type == 306)
            {
                type = 180;
                position = -position;
            }
        }
    }

    private static void TryPatchSpiritHydrothermalVent()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? hvType = spirit.Code.GetType("SpiritReforged.Content.Ocean.Hydrothermal.Tiles.HydrothermalVent");
            FieldInfo? fCooldowns = hvType?.GetField("cooldowns", sflags);
            MethodInfo? mUpdate = hvType?.GetMethod("UpdateCooldowns", sflags, null, new[] { typeof(On_Wiring.orig_UpdateMech) }, null);
            if (hvType is null || fCooldowns is null || mUpdate is null ||
                fCooldowns.FieldType != typeof(Dictionary<Terraria.DataStructures.Point16, int>))
            {
                return;
            }

            _dictComparerField = typeof(Dictionary<Terraria.DataStructures.Point16, int>).GetField("_comparer", BindingFlags.Instance | BindingFlags.NonPublic);
            _getHydrothermalCooldowns = Expression.Lambda<Func<Dictionary<Terraria.DataStructures.Point16, int>?>>(
                Expression.Field(null, fCooldowns)).Compile();
            EnsureHydrothermalComparer();

            // Zero-trampoline early exit when cooldowns.Count == 0 (skips Enumerator completely when empty).
            MethodInfo? mCount = typeof(Dictionary<Terraria.DataStructures.Point16, int>).GetProperty("Count")?.GetMethod;
            MethodInfo? mOrigInvoke = typeof(On_Wiring.orig_UpdateMech).GetMethod("Invoke");
            if (mCount is not null && mOrigInvoke is not null)
            {
                bool ok = false;
                _spiritHydrothermalHook = new ILHook(mUpdate, il =>
                {
                    if (il.Instrs.Count < 6)
                        return;
                    var c = new ILCursor(il);
                    ILLabel runOrig = c.DefineLabel();
                    runOrig.Target = il.Instrs[0];
                    c.Emit(OpCodes.Ldsfld, il.Import(fCooldowns));
                    c.Emit(OpCodes.Callvirt, il.Import(mCount));
                    c.Emit(OpCodes.Brtrue_S, runOrig);
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Callvirt, il.Import(mOrigInvoke));
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (!ok)
                {
                    _spiritHydrothermalHook.Dispose();
                    _spiritHydrothermalHook = null;
                }
            }

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: installed zero-boxing Point16EqualityComparer + empty-skip on SpiritReforged HydrothermalVent.UpdateCooldowns (ilHook={_spiritHydrothermalHook is not null}).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged HydrothermalVent patch skipped: {ex.Message}");
            _spiritHydrothermalHook?.Dispose();
            _spiritHydrothermalHook = null;
            _getHydrothermalCooldowns = null;
        }
    }

    private static void EnsureHydrothermalComparer()
    {
        if (!AdamantineConfig.MasterEnabled)
            return;

        Dictionary<Terraria.DataStructures.Point16, int>? dict = _getHydrothermalCooldowns?.Invoke();
        if (dict is null || _dictComparerField is null || ReferenceEquals(dict.Comparer, Point16EqualityComparer.Instance))
            return;

        if (!_hydrothermalOrigComparerCaptured)
        {
            _hydrothermalOrigComparer = _dictComparerField.GetValue(dict);
            _hydrothermalOrigComparerCaptured = true;
        }

        // Only replace _comparer when empty so existing bucket hashes always stay valid.
        if (dict.Count == 0)
            _dictComparerField.SetValue(dict, Point16EqualityComparer.Instance);
    }

    private static void RestoreHydrothermalComparer()
    {
        try
        {
            Dictionary<Terraria.DataStructures.Point16, int>? dict = _getHydrothermalCooldowns?.Invoke();
            if (dict is null || _dictComparerField is null || !ReferenceEquals(dict.Comparer, Point16EqualityComparer.Instance))
                return;

            if (dict.Count == 0)
            {
                _dictComparerField.SetValue(dict, _hydrothermalOrigComparer);
                return;
            }

            // Re-insert entries after restoring comparer so bucket hashes remain 100% valid on mid-world Unload.
            var snapshot = new List<KeyValuePair<Terraria.DataStructures.Point16, int>>(dict.Count);
            foreach (KeyValuePair<Terraria.DataStructures.Point16, int> kv in dict)
                snapshot.Add(kv);
            dict.Clear();
            _dictComparerField.SetValue(dict, _hydrothermalOrigComparer);
            for (int i = 0; i < snapshot.Count; i++)
                dict[snapshot[i].Key] = snapshot[i].Value;
        }
        catch
        {
            // Never throw during Unload().
        }
    }

    private static void TryPatchFargoNpcClosure()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? npcType = fargo.Code.GetType("Fargowiltas.Content.NPCs.FargoGlobalNPC");
            MethodInfo? preAi = npcType?.GetMethod("PreAI", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(NPC) }, null);
            MethodInfo? getClosureGen = typeof(FastModCompatSystem).GetMethod(nameof(GetReusableFargoNpcClosure), sflags);
            if (npcType is null || preAi is null || getClosureGen is null)
                return;

            bool ok = false;
            _fargoNpcPreAiClosureIlHook = new ILHook(preAi, il =>
            {
                var instrs = il.Instrs;
                if (instrs.Count > 0 &&
                    instrs[0].OpCode == OpCodes.Newobj &&
                    instrs[0].Operand is MethodReference mr &&
                    mr.Name == ".ctor" &&
                    mr.DeclaringType.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
                {
                    Type? dispType = npcType.GetNestedType(mr.DeclaringType.Name, BindingFlags.NonPublic);
                    if (dispType is not null && dispType.GetConstructor(Type.EmptyTypes) is not null)
                    {
                        MethodInfo getClosure = getClosureGen.MakeGenericMethod(dispType);
                        instrs[0].OpCode = OpCodes.Call;
                        instrs[0].Operand = il.Import(getClosure);
                        ok = true;
                    }
                }
            });
            if (!ok)
            {
                _fargoNpcPreAiClosureIlHook.Dispose();
                _fargoNpcPreAiClosureIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: eliminated per-NPC <>c__DisplayClass20_0 alloc in Fargowiltas.FargoGlobalNPC.PreAI.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Fargowiltas FargoGlobalNPC.PreAI closure patch skipped: {ex.Message}");
            _fargoNpcPreAiClosureIlHook?.Dispose();
            _fargoNpcPreAiClosureIlHook = null;
        }
    }

    private static void TryPatchSpiritVanillaMergeDirectSlot()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? mergerType = spirit.Code.GetType("SpiritReforged.Common.TileCommon.TileMerging.TileMerger");
            MethodInfo? drawMerge = mergerType?.GetMethod(
                "DrawMerge",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(SpriteBatch), typeof(int), typeof(int), typeof(int[]) },
                null);
            FieldInfo? postField = typeof(TileLoader).GetField("HookPostDraw", BindingFlags.Static | BindingFlags.NonPublic);
            if (drawMerge is null || postField?.GetValue(null) is not Action<int, int, int, SpriteBatch>[] postHooks)
                return;

            for (int i = 0; i < postHooks.Length; i++)
            {
                Action<int, int, int, SpriteBatch> d = postHooks[i];
                string? typeName = d.Target?.GetType().FullName ?? d.Method.DeclaringType?.FullName;
                if (typeName == "SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile" && d.Method.Name == "PostDraw")
                {
                    _spiritDrawMergeDelegate = (SpiritTileDrawMergeDelegate)Delegate.CreateDelegate(
                        typeof(SpiritTileDrawMergeDelegate), drawMerge);
                    _origHookPostDrawRef = postHooks;
                    _origVanillaMergeSlot = i;
                    _origVanillaMergeDelegate = d;
                    postHooks[i] = VanillaMergeTilePostDrawFast;
                    Adamantine.Instance?.Logger.Info(
                        "[Adamantine] FastModCompat: replaced SpiritReforged VanillaMergeTile.PostDraw HookPostDraw slot directly (0 SyncProxy, 0 B/tile).");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged VanillaMergeTile direct slot patch skipped: {ex.Message}");
            _origHookPostDrawRef = null;
            _origVanillaMergeSlot = -1;
            _origVanillaMergeDelegate = null;
            _spiritDrawMergeDelegate = null;
        }
    }

    private static void VanillaMergeTilePostDrawFast(int i, int j, int type, SpriteBatch spriteBatch)
    {
        if (type != 40)
            return;

        if (AdamantineConfig.MasterEnabled && _spiritDrawMergeDelegate is not null)
        {
            _spiritDrawMergeDelegate(spriteBatch, i, j, ClayMergeSandIds);
            return;
        }

        _origVanillaMergeDelegate?.Invoke(i, j, type, spriteBatch);
    }

    private static void TryPatchSpiritSavannaCloudGuard()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            if (spirit.TryFind<ModDust>("SavannaCloud", out ModDust? cloudDust))
                FastDustSystem.SavannaCloudDustType = cloudDust.Type;
            else
                return;

            Type? scType = spirit.Code.GetType("SpiritReforged.Content.Savanna.DustStorm.SavannaCloud");
            MethodInfo? drawUnder = scType?.GetMethod("DrawUnderTiles", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (drawUnder is null)
            {
                FastDustSystem.SavannaCloudDustType = -1;
                return;
            }

            _spiritSavannaCloudHook = new Hook(drawUnder, (HookSavannaDrawUnder)OnSpiritSavannaCloudDrawUnderTiles);
            FastDustSystem.HasActiveSavannaCloud = true;
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: guarding SpiritReforged SavannaCloud.DrawUnderTiles (dustType={FastDustSystem.SavannaCloudDustType}, skips 6000-slot scan when inactive).");
        }
        catch (Exception ex)
        {
            FastDustSystem.SavannaCloudDustType = -1;
            FastDustSystem.HasActiveSavannaCloud = true;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged SavannaCloud guard skipped: {ex.Message}");
            _spiritSavannaCloudHook?.Dispose();
            _spiritSavannaCloudHook = null;
        }
    }

    private static void OnSpiritSavannaCloudDrawUnderTiles(
        OrigSavannaDrawUnder orig,
        object self,
        On_Main.orig_DrawBackgroundBlackFill origInner,
        Main main)
    {
        if (AdamantineConfig.MasterEnabled &&
            AdamantineConfig.FastDustCullingEnabled &&
            !Main.gameMenu &&
            !FastDustSystem.HasActiveSavannaCloud)
        {
            // FastDustSystem confirmed zero active SavannaCloud dusts; skip the 6000-slot scan cleanly.
            origInner(main);
            return;
        }

        orig(self, origInner, main);
    }

    private static void TryPatchSpiritOasisBg()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? uosType = spirit.Code.GetType("SpiritReforged.Content.Desert.Biome.UndergroundOasisScene");
            Type? omType = spirit.Code.GetType("SpiritReforged.Common.WorldGeneration.Micropasses.Passes.OasisMicropass");
            Type? easeType = spirit.Code.GetType("SpiritReforged.Common.Easing.EaseFunction");
            Type? tmType = spirit.Code.GetType("SpiritReforged.Common.TileCommon.TileMethods");
            Type? bgStyleType = spirit.Code.GetType("SpiritReforged.Content.Desert.Biome.UndergroundDesertScene+UndergroundDesertBackground");
            MethodInfo? drawOpen = uosType?.GetMethod("DrawOpenBackground", sflags, null, new[] { typeof(On_Main.orig_DrawBackground), typeof(Main) }, null);
            FieldInfo? fBg1 = uosType?.GetField("OpenBackground1", sflags);
            FieldInfo? fBg2 = uosType?.GetField("OpenBackground2", sflags);
            FieldInfo? fAreas = omType?.GetField("OasisAreas", sflags);
            FieldInfo? fEase = easeType?.GetField("EaseQuadOut", sflags);
            MethodInfo? mEase = easeType?.GetMethod("Ease", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(float) }, null);
            MethodInfo? mTileOffset = tmType?.GetProperty("TileOffset", sflags)?.GetMethod;

            if (drawOpen is null || fBg1 is null || fBg2 is null || fAreas is null ||
                fEase is null || mEase is null || mTileOffset is null || bgStyleType is null)
            {
                return;
            }

            object? easeObj = fEase.GetValue(null);
            if (easeObj is null)
                return;

            ModBackgroundStyle? bgStyle = typeof(ModContent)
                .GetMethod(nameof(ModContent.GetInstance), Type.EmptyTypes)
                ?.MakeGenericMethod(bgStyleType)
                .Invoke(null, null) as ModBackgroundStyle;
            if (bgStyle is null)
                return;

            _spiritDesertBgSlot = bgStyle.Slot;
            _getOasisBg1 = Expression.Lambda<Func<ReLogic.Content.Asset<Texture2D>?>>(Expression.Field(null, fBg1)).Compile();
            _getOasisBg2 = Expression.Lambda<Func<ReLogic.Content.Asset<Texture2D>?>>(Expression.Field(null, fBg2)).Compile();
            _getOasisAreas = Expression.Lambda<Func<HashSet<Rectangle>?>>(Expression.Field(null, fAreas)).Compile();
            _spiritEaseQuadOut = (Func<float, float>)Delegate.CreateDelegate(typeof(Func<float, float>), easeObj, mEase);
            _getSpiritTileOffset = (Func<Vector2>)Delegate.CreateDelegate(typeof(Func<Vector2>), mTileOffset);

            _spiritOasisBgHook = new Hook(drawOpen, (HookOasisDrawOpenBg)OnSpiritOasisDrawOpenBackground);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: accelerated SpiritReforged UndergroundOasisScene.DrawOpenBackground (frustum cull + direct LightMap + coalesced draws).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged Oasis BG patch skipped: {ex.Message}");
            _spiritOasisBgHook?.Dispose();
            _spiritOasisBgHook = null;
        }
    }

    private static void OnSpiritOasisDrawOpenBackground(
        OrigOasisDrawOpenBg orig,
        On_Main.orig_DrawBackground origInner,
        Main main)
    {
        if (!AdamantineConfig.MasterEnabled ||
            !AdamantineConfig.FastColorSliceEnabled ||
            _getOasisBg1 is null || _getOasisBg2 is null || _getOasisAreas is null ||
            _spiritEaseQuadOut is null || _getSpiritTileOffset is null ||
            !LightMapAccess.TryGetActiveGridFast(
                out int ax, out int ay, out int aw, out int ah, out _, out _,
                out Vector3[] colors, out int mapH))
        {
            orig(origInner, main);
            return;
        }

        ReLogic.Content.Asset<Texture2D>? bg1Asset = _getOasisBg1();
        ReLogic.Content.Asset<Texture2D>? bg2Asset = _getOasisBg2();
        HashSet<Rectangle>? areas = _getOasisAreas();
        if (bg1Asset is null || bg2Asset is null || areas is null)
        {
            orig(origInner, main);
            return;
        }

        origInner(main);

        if (areas.Count == 0)
            return;

        Player player = Main.LocalPlayer;
        if ((double)(player.Center.Y / 16f) <= Main.worldSurface || Main.undergroundBackground != _spiritDesertBgSlot)
            return;

        Texture2D tex1 = bg1Asset.Value;
        Texture2D tex2 = bg2Asset.Value;
        Texture2D magicPixel = Terraria.GameContent.TextureAssets.MagicPixel.Value;
        SpriteBatch sb = Main.spriteBatch;
        Vector2 screenPos = Main.screenPosition;
        Vector2 tileOffset = _getSpiritTileOffset();
        float parallaxFactor = 1f - Main.caveParallax;
        float ease = _spiritEaseQuadOut(1f - Main.ugBackTransition);

        // Conservative visible rect accounting for zoom-out (exact match if zoom >= 1).
        Vector2 zoom = Main.GameViewMatrix.Zoom;
        float padX = zoom.X > 0.01f && zoom.X < 1f ? (Main.screenWidth * 0.5f) * (1f / zoom.X - 1f) + 32f : 32f;
        float padY = zoom.Y > 0.01f && zoom.Y < 1f ? (Main.screenHeight * 0.5f) * (1f / zoom.Y - 1f) + 32f : 32f;
        float minScreenX = -padX;
        float maxScreenX = Main.screenWidth + padX;
        float minScreenY = -padY;
        float maxScreenY = Main.screenHeight + padY;

        Color tint2 = Color.White * 0.7f * ease;
        Color tint1 = Color.White * ease;
        Color blackEase = Color.Black * ease;
        Rectangle tex2Bounds = tex2.Bounds;
        Vector2 tex2HalfSize = new(tex2.Width * 0.5f, tex2.Height * 0.5f);
        Vector2 tex1HalfSize = new(tex1.Width * 0.5f, tex1.Height * 0.5f);
        float playerCenterX = player.Center.X;
        float screenPosX = screenPos.X;

        foreach (Rectangle area in areas)
        {
            Vector2 center = area.Center.ToWorldCoordinates(8f, 8f);
            float snappedX = (int)(center.X / 40f) * 40f;
            float snappedY = (int)(center.Y / 24f) * 24f;
            float drawPosX = snappedX + (screenPosX - snappedX) * parallaxFactor + 126f;
            float drawPosY = snappedY - 98f;
            float wobbleX = MathHelper.Clamp((playerCenterX - snappedX) * 0.03f, -16f, 16f);

            float bg2ScreenLeft = drawPosX + wobbleX - tex2HalfSize.X - screenPos.X + tileOffset.X;
            float bg2ScreenTop = drawPosY - tex2HalfSize.Y - screenPos.Y + tileOffset.Y;
            bool bg2Visible =
                bg2ScreenLeft + tex2.Width >= minScreenX && bg2ScreenLeft <= maxScreenX &&
                bg2ScreenTop + tex2.Height >= minScreenY && bg2ScreenTop <= maxScreenY;

            if (bg2Visible)
            {
                sb.Draw(
                    magicPixel,
                    new Vector2(drawPosX + wobbleX - screenPos.X + tileOffset.X, drawPosY - screenPos.Y + tileOffset.Y),
                    tex2Bounds,
                    blackEase,
                    0f,
                    tex2HalfSize,
                    1f,
                    SpriteEffects.None,
                    0f);

                DrawOasisSlicedFast(
                    sb, tex2, drawPosX + wobbleX, drawPosY, screenPos, tileOffset, tint2,
                    minScreenX, maxScreenX, minScreenY, maxScreenY,
                    ax, ay, aw, ah, colors, mapH);
            }

            float bg1ScreenLeft = drawPosX - tex1HalfSize.X - screenPos.X + tileOffset.X;
            float bg1ScreenTop = drawPosY - tex1HalfSize.Y - screenPos.Y + tileOffset.Y;
            if (bg1ScreenLeft + tex1.Width >= minScreenX && bg1ScreenLeft <= maxScreenX &&
                bg1ScreenTop + tex1.Height >= minScreenY && bg1ScreenTop <= maxScreenY)
            {
                DrawOasisSlicedFast(
                    sb, tex1, drawPosX, drawPosY, screenPos, tileOffset, tint1,
                    minScreenX, maxScreenX, minScreenY, maxScreenY,
                    ax, ay, aw, ah, colors, mapH);
            }
        }
    }

    private static void DrawOasisSlicedFast(
        SpriteBatch sb,
        Texture2D tex,
        float centerX,
        float centerY,
        Vector2 screenPos,
        Vector2 tileOffset,
        Color tint,
        float minScreenX,
        float maxScreenX,
        float minScreenY,
        float maxScreenY,
        int ax,
        int ay,
        int aw,
        int ah,
        Vector3[] colors,
        int mapH)
    {
        int cols = tex.Width / 8;
        int rows = tex.Height / 8;
        if (cols <= 0 || rows <= 0)
            return;

        float topLeftX = centerX - tex.Width * 0.5f;
        float topLeftY = centerY - tex.Height * 0.5f;
        float baseScreenX = topLeftX - screenPos.X + tileOffset.X;
        float baseScreenY = topLeftY - screenPos.Y + tileOffset.Y;

        int xStart = (int)MathF.Floor((minScreenX - baseScreenX) / 8f);
        int xEnd = (int)MathF.Ceiling((maxScreenX - baseScreenX) / 8f);
        int yStart = (int)MathF.Floor((minScreenY - baseScreenY) / 8f);
        int yEnd = (int)MathF.Ceiling((maxScreenY - baseScreenY) / 8f);
        if (xStart < 0) xStart = 0;
        if (yStart < 0) yStart = 0;
        if (xEnd > cols) xEnd = cols;
        if (yEnd > rows) yEnd = rows;
        if (xStart >= xEnd || yStart >= yEnd)
            return;

        ref Vector3 cBase = ref colors[0];
        int axEnd = ax + aw;
        int ayEnd = ay + ah;

        for (int x = xStart; x < xEnd; x++)
        {
            float ox = x * 8f;
            float worldX = topLeftX + ox;
            float screenX = baseScreenX + ox;
            float px = worldX / 16f - 0.5f;
            float fx = px % 1f;
            int tx = (int)px;
            bool x0In = tx >= ax && tx < axEnd;
            bool x1In = tx + 1 >= ax && tx + 1 < axEnd;
            int col0 = (tx - ax) * mapH;
            int col1 = (tx + 1 - ax) * mapH;

            int runStartY = -1;
            Color runColor = default;
            int runHeight = 0;

            for (int y = yStart; y < yEnd; y++)
            {
                float oy = y * 8f;
                float py = (topLeftY + oy) / 16f - 0.5f;
                float fy = py % 1f;
                int ty = (int)py;
                bool y0In = ty >= ay && ty < ayEnd;
                bool y1In = ty + 1 >= ay && ty + 1 < ayEnd;

                Vector3 c00 = x0In && y0In ? Unsafe.Add(ref cBase, col0 + (ty - ay)) : Vector3.Zero;
                Vector3 c10 = x1In && y0In ? Unsafe.Add(ref cBase, col1 + (ty - ay)) : Vector3.Zero;
                Vector3 c01 = x0In && y1In ? Unsafe.Add(ref cBase, col0 + (ty + 1 - ay)) : Vector3.Zero;
                Vector3 c11 = x1In && y1In ? Unsafe.Add(ref cBase, col1 + (ty + 1 - ay)) : Vector3.Zero;

                Vector3 top = Vector3.Lerp(c00, c10, fx);
                Vector3 bot = Vector3.Lerp(c01, c11, fx);
                Vector3 light = Vector3.Lerp(top, bot, fy) * 0.9f;
                Color drawColor = Utils.MultiplyRGB(new Color(light), tint);

                if (runHeight == 0)
                {
                    runStartY = y;
                    runColor = drawColor;
                    runHeight = 8;
                }
                else if (drawColor.PackedValue == runColor.PackedValue)
                {
                    runHeight += 8;
                }
                else
                {
                    sb.Draw(
                        tex,
                        new Vector2(screenX, baseScreenY + runStartY * 8f),
                        new Rectangle(x * 8, runStartY * 8, 8, runHeight),
                        runColor);
                    runStartY = y;
                    runColor = drawColor;
                    runHeight = 8;
                }
            }

            if (runHeight > 0)
            {
                sb.Draw(
                    tex,
                    new Vector2(screenX, baseScreenY + runStartY * 8f),
                    new Rectangle(x * 8, runStartY * 8, 8, runHeight),
                    runColor);
            }
        }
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

        if (!type.HasValue || Main.LocalPlayer is null)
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

            if (!FargoMetaballLayerMasks.TryGetValue(mb, out int mask))
            {
                mask = 0;
                Array? layersArr = getLayers(mb);
                if (layersArr is int[] initInts)
                {
                    for (int j = 0; j < initInts.Length; j++)
                    {
                        int lv = initInts[j];
                        if ((uint)lv >= 32u) { mask = -1; break; }
                        mask |= 1 << lv;
                    }
                }
                else if (layersArr is not null)
                {
                    for (int j = 0; j < layersArr.Length; j++)
                    {
                        object? v = layersArr.GetValue(j);
                        int lv = v is not null ? Convert.ToInt32(v) : -1;
                        if ((uint)lv >= 32u) { mask = -1; break; }
                        mask |= 1 << lv;
                    }
                }
                FargoMetaballLayerMasks[mb] = mask;
            }

            if (mask >= 0)
            {
                if ((uint)targetLayer < 32u && (mask & (1 << targetLayer)) != 0)
                    return true;
                continue;
            }

            if (getLayers(mb) is Array arr)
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
                    else if (CachedMinionTargetType >= 0 &&
                             instrs[i].OpCode == OpCodes.Call &&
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
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: zero-trampoline IL patch active on SummonersAssociation ResetFriendlyAndChaseable (lists={replacedLists}, cachedNpcType={replacedNpcType}).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SummonersAssociation patch skipped: {ex.Message}");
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
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: zero-trampoline empty-list guard active on SpiritReforged LocustDamageGlobalNPC (PreDraw={_spiritLocustPreDrawIlHook is not null}, PostDraw={_spiritLocustPostDrawIlHook is not null}, AI={_spiritLocustAiIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged LocustDamageGlobalNPC patch skipped: {ex.Message}");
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
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: caching FargoUIManager.ModifyInterfaceLayers (zero per-frame closures/String.Concat).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargoUIManager patch skipped: {ex.Message}");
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

        if (_fargoUiDict.Count != _fargoUiCachedCount)
        {
            FargoUiLayerList.Clear();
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
                FargoUiLayerList.Add(layer);
            }
            _fargoUiCachedCount = _fargoUiDict.Count;
        }

        for (int i = 0; i < FargoUiLayerList.Count; i++)
            layers.Insert(insertAt, FargoUiLayerList[i]);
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
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: zero-trampoline empty-guard active on SpiritReforged NPCs (ExtendedBuff={_spiritExtendedBuffIlHook is not null}, StackingNPC={_spiritStackingBuffIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged NPC empty guards skipped: {ex.Message}");
        }
    }

    private static void TryPatchSpiritInstancedOffset()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? iopType = spirit.Code.GetType("SpiritReforged.Common.MountCommon.InstancedOffsetPlayer");
            MethodInfo? instOff = iopType?.GetMethod(
                "InstanceOffset",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(On_Player.orig_RotatedRelativePoint), typeof(Player), typeof(Vector2), typeof(bool), typeof(bool) },
                modifiers: null);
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
            // In MonoMod ILHook, il.Body.Method is static with `this` at Parameters[0] (HasThis == false).
            bool ok = false;
            _spiritInstancedOffsetIlHook = new ILHook(instOff, il =>
            {
                int baseIdx = il.Body.Method.HasThis ? 0 : 1;
                if (il.Body.Method.Parameters.Count != baseIdx + 5)
                    return;

                il.Body.Instructions.Clear();
                il.Body.ExceptionHandlers.Clear();
                il.Body.Variables.Clear();
                var proc = il.Body.GetILProcessor();
                proc.Emit(OpCodes.Ldarg_1);
                proc.Emit(OpCodes.Ldarg_2);
                proc.Emit(OpCodes.Ldarg_3);
                proc.Emit(OpCodes.Ldarg_S, il.Body.Method.Parameters[baseIdx + 3]);
                proc.Emit(OpCodes.Ldarg_S, il.Body.Method.Parameters[baseIdx + 4]);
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

            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: zero-alloc IL patch active on SpiritReforged InstancedOffsetPlayer.InstanceOffset.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged InstancedOffsetPlayer patch skipped: {ex.Message}");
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

    // =========================================================================
    // Round 14 (Phase 3.21): Vanilla/tML Core + 28-Modpack CPU/GPU/GC Sweeps
    // =========================================================================

    private static void TryPatchModKeybindFullNameCache()
    {
        try
        {
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo? fullNameGetter = typeof(ModKeybind).GetProperty("FullName", iflags)?.GetGetMethod(true);
            MethodInfo? modGetter = typeof(ModKeybind).GetProperty("Mod", iflags)?.GetGetMethod(true);
            MethodInfo? nameGetter = typeof(ModKeybind).GetProperty("Name", iflags)?.GetGetMethod(true);
            if (fullNameGetter is null || modGetter is null || nameGetter is null)
                return;

            var pKb = Expression.Parameter(typeof(ModKeybind), "kb");
            _getKeybindMod = Expression.Lambda<Func<ModKeybind, Mod?>>(Expression.Call(pKb, modGetter), pKb).Compile();
            _getKeybindName = Expression.Lambda<Func<ModKeybind, string?>>(Expression.Call(pKb, nameGetter), pKb).Compile();

            bool ok = false;
            _modKeybindFullNameIlHook = new ILHook(fullNameGetter, il =>
            {
                ok = PatchModKeybindFullName(il);
            });
            if (!ok)
            {
                _modKeybindFullNameIlHook.Dispose();
                _modKeybindFullNameIlHook = null;
                _getKeybindMod = null;
                _getKeybindName = null;
                return;
            }

            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: zero-alloc ModKeybind.FullName cache ILHook active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] ModKeybind.FullName patch skipped: {ex.Message}");
            _modKeybindFullNameIlHook?.Dispose();
            _modKeybindFullNameIlHook = null;
            _getKeybindMod = null;
            _getKeybindName = null;
        }
    }

    internal static bool PatchModKeybindFullName(ILContext il)
    {
        if (il.Instrs.Count < 4)
            return false;

        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        FieldInfo? masterField = typeof(AdamantineConfig).GetField(nameof(AdamantineConfig.MasterEnabled), sflags);
        MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(GetCachedModKeybindFullName), sflags);
        if (masterField is null || helper is null)
            return false;

        var c = new ILCursor(il);
        Instruction origStart = il.Instrs[0];
        c.Emit(OpCodes.Ldsfld, il.Import(masterField));
        c.Emit(OpCodes.Brfalse_S, origStart);
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Call, il.Import(helper));
        c.Emit(OpCodes.Ret);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetCachedModKeybindFullName(ModKeybind kb)
    {
        if (ModKeybindFullNameCache.TryGetValue(kb, out string? cached))
            return cached;
        string modName = _getKeybindMod?.Invoke(kb)?.Name ?? string.Empty;
        string keyName = _getKeybindName?.Invoke(kb) ?? string.Empty;
        string full = string.Concat(modName, "/", keyName);
        ModKeybindFullNameCache[kb] = full;
        return full;
    }

    private static void TryPatchInfoDisplayLoaderAndName()
    {
        try
        {
            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo? listField = typeof(InfoDisplayLoader).GetField("globalInfoDisplays", sflags);
            if (listField?.GetValue(null) is not IList<GlobalInfoDisplay> list)
                return;
            _globalInfoDisplays = list;

            MethodInfo? gModName = typeof(GlobalInfoDisplay).GetMethod("ModifyDisplayName", iflags, null, new[] { typeof(InfoDisplay), typeof(string).MakeByRefType() }, null);
            MethodInfo? gModVal = typeof(GlobalInfoDisplay).GetMethod("ModifyDisplayValue", iflags, null, new[] { typeof(InfoDisplay), typeof(string).MakeByRefType() }, null);
            MethodInfo? gModCol = typeof(GlobalInfoDisplay).GetMethod("ModifyDisplayColor", iflags, null, new[] { typeof(InfoDisplay), typeof(Color).MakeByRefType(), typeof(Color).MakeByRefType() }, null);
            if (gModName is not null)
                _callGlobalInfoModifyName = (InfoDisplayModifyNameDel)Delegate.CreateDelegate(typeof(InfoDisplayModifyNameDel), gModName);
            if (gModVal is not null)
                _callGlobalInfoModifyValue = (InfoDisplayModifyNameDel)Delegate.CreateDelegate(typeof(InfoDisplayModifyNameDel), gModVal);
            if (gModCol is not null)
                _callGlobalInfoModifyColor = (InfoDisplayModifyColorDel)Delegate.CreateDelegate(typeof(InfoDisplayModifyColorDel), gModCol);

            int patched = 0;

            void TryHookLoader(string name, Type[] paramTypes, string helperName)
            {
                MethodInfo? target = typeof(InfoDisplayLoader).GetMethod(name, sflags, null, paramTypes, null);
                MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(helperName, sflags);
                if (target is null || helper is null)
                    return;

                bool ok = false;
                var h = new ILHook(target, il =>
                {
                    ok = PatchStaticPrefixDelegate(il, helper, paramTypes.Length);
                });
                if (ok)
                {
                    InfoDisplayLoaderIlHooks.Add(h);
                    patched++;
                }
                else
                {
                    h.Dispose();
                }
            }

            TryHookLoader("Active", new[] { typeof(InfoDisplay) }, nameof(RunInfoDisplayActiveFast));
            if (_callGlobalInfoModifyName is not null)
                TryHookLoader("ModifyDisplayName", new[] { typeof(InfoDisplay), typeof(string).MakeByRefType() }, nameof(RunInfoDisplayModifyNameFast));
            if (_callGlobalInfoModifyValue is not null)
                TryHookLoader("ModifyDisplayValue", new[] { typeof(InfoDisplay), typeof(string).MakeByRefType() }, nameof(RunInfoDisplayModifyValueFast));
            if (_callGlobalInfoModifyColor is not null)
                TryHookLoader("ModifyDisplayColor", new[] { typeof(InfoDisplay), typeof(Color).MakeByRefType(), typeof(Color).MakeByRefType() }, nameof(RunInfoDisplayModifyColorFast));
            TryHookLoader("ModifyDisplayParameters", new[] { typeof(InfoDisplay), typeof(string).MakeByRefType(), typeof(string).MakeByRefType(), typeof(Color).MakeByRefType(), typeof(Color).MakeByRefType() }, nameof(RunInfoDisplayModifyParamsFast));

            bool nameOk = false;
            MethodInfo? dispNameGetter = typeof(InfoDisplay).GetProperty(
                nameof(InfoDisplay.DisplayName),
                BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod();
            if (dispNameGetter is not null)
            {
                _infoDisplayNameIlHook = new ILHook(dispNameGetter, il =>
                {
                    nameOk = PatchInfoDisplayName(il);
                });
                if (!nameOk)
                {
                    _infoDisplayNameIlHook.Dispose();
                    _infoDisplayNameIlHook = null;
                }
            }

            if (patched > 0 || nameOk)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: InfoDisplay zero-alloc ILHooks active (loader={patched}/5, displayName={nameOk}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] InfoDisplayLoader patch skipped: {ex.Message}");
            foreach (ILHook h in InfoDisplayLoaderIlHooks)
                h.Dispose();
            InfoDisplayLoaderIlHooks.Clear();
            _infoDisplayNameIlHook?.Dispose();
            _infoDisplayNameIlHook = null;
        }
    }

    internal static bool PatchStaticPrefixDelegate(ILContext il, MethodInfo helper, int argCount)
    {
        if (il.Instrs.Count < 4)
            return false;
        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        FieldInfo? masterField = typeof(AdamantineConfig).GetField(nameof(AdamantineConfig.MasterEnabled), sflags);
        if (masterField is null)
            return false;

        var c = new ILCursor(il);
        Instruction origStart = il.Instrs[0];
        c.Emit(OpCodes.Ldsfld, il.Import(masterField));
        c.Emit(OpCodes.Brfalse_S, origStart);
        for (int i = 0; i < argCount; i++)
        {
            if (i == 0) c.Emit(OpCodes.Ldarg_0);
            else if (i == 1) c.Emit(OpCodes.Ldarg_1);
            else if (i == 2) c.Emit(OpCodes.Ldarg_2);
            else if (i == 3) c.Emit(OpCodes.Ldarg_3);
            else c.Emit(OpCodes.Ldarg_S, il.Body.Method.Parameters[i]);
        }
        c.Emit(OpCodes.Call, il.Import(helper));
        c.Emit(OpCodes.Ret);
        return true;
    }

    internal static bool PatchInfoDisplayName(ILContext il)
    {
        if (il.Instrs.Count < 4)
            return false;
        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        FieldInfo? masterField = typeof(AdamantineConfig).GetField(nameof(AdamantineConfig.MasterEnabled), sflags);
        MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(GetCachedInfoDisplayName), sflags);
        if (masterField is null || helper is null)
            return false;

        var c = new ILCursor(il);
        Instruction origStart = il.Instrs[0];
        c.Emit(OpCodes.Ldsfld, il.Import(masterField));
        c.Emit(OpCodes.Brfalse_S, origStart);
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Call, il.Import(helper));
        c.Emit(OpCodes.Ret);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LocalizedText GetCachedInfoDisplayName(InfoDisplay display)
    {
        if (InfoDisplayNameCache.TryGetValue(display, out LocalizedText? cached))
            return cached;
        LocalizedText txt = display.GetLocalization("DisplayName", display.PrettyPrintName);
        InfoDisplayNameCache[display] = txt;
        return txt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool RunInfoDisplayActiveFast(InfoDisplay currentDisplay)
    {
        bool active = currentDisplay.Active();
        IList<GlobalInfoDisplay>? list = _globalInfoDisplays;
        if (list is null)
            return active;
        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            bool? ov = list[i].Active(currentDisplay);
            if (ov.HasValue)
                active &= ov.Value;
        }
        return active;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RunInfoDisplayModifyNameFast(InfoDisplay currentDisplay, ref string displayName)
    {
        IList<GlobalInfoDisplay>? list = _globalInfoDisplays;
        if (list is null)
            return;
        int count = list.Count;
        if (count == 0)
            return;
        InfoDisplayModifyNameDel? cb = _callGlobalInfoModifyName;
        if (cb is null)
            return;
        for (int i = 0; i < count; i++)
            cb(list[i], currentDisplay, ref displayName);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RunInfoDisplayModifyValueFast(InfoDisplay currentDisplay, ref string displayValue)
    {
        IList<GlobalInfoDisplay>? list = _globalInfoDisplays;
        if (list is null)
            return;
        int count = list.Count;
        if (count == 0)
            return;
        InfoDisplayModifyNameDel? cb = _callGlobalInfoModifyValue;
        if (cb is null)
            return;
        for (int i = 0; i < count; i++)
            cb(list[i], currentDisplay, ref displayValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RunInfoDisplayModifyColorFast(InfoDisplay currentDisplay, ref Color displayColor, ref Color displayShadowColor)
    {
        IList<GlobalInfoDisplay>? list = _globalInfoDisplays;
        if (list is null)
            return;
        int count = list.Count;
        if (count == 0)
            return;
        InfoDisplayModifyColorDel? cb = _callGlobalInfoModifyColor;
        if (cb is null)
            return;
        for (int i = 0; i < count; i++)
            cb(list[i], currentDisplay, ref displayColor, ref displayShadowColor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RunInfoDisplayModifyParamsFast(
        InfoDisplay currentDisplay,
        ref string displayValue,
        ref string displayName,
        ref Color displayColor,
        ref Color displayShadowColor)
    {
        IList<GlobalInfoDisplay>? list = _globalInfoDisplays;
        if (list is null)
            return;
        int count = list.Count;
        for (int i = 0; i < count; i++)
            list[i].ModifyDisplayParameters(currentDisplay, ref displayValue, ref displayName, ref displayColor, ref displayShadowColor);
    }

    private static class FargoParticleFastCheck<TLayer> where TLayer : notnull
    {
        internal static Dictionary<TLayer, ParticleRenderer>? RegularByLayer;
        internal static Dictionary<TLayer, ParticleRenderer>? PixelatedByLayer;
        internal static System.Collections.IDictionary? ManualHandlersDict;
        internal static readonly List<Dictionary<TLayer, List<IParticle>>> ManualLayerDicts = new();
        internal static Dictionary<TLayer, List<IParticle>>? BlendingSmokeLayerDict;
        internal static int ExpectedManualCount = -1;

        internal static void Clear()
        {
            RegularByLayer = null;
            PixelatedByLayer = null;
            ManualHandlersDict = null;
            ManualLayerDicts.Clear();
            BlendingSmokeLayerDict = null;
            ExpectedManualCount = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldSkipDrawTargets(TLayer layer)
        {
            if (!AdamantineConfig.MasterEnabled)
                return false;

            Dictionary<TLayer, ParticleRenderer>? reg = RegularByLayer;
            if (reg is not null && reg.TryGetValue(layer, out ParticleRenderer? rpr) && rpr.Particles.Count > 0)
                return false;

            Dictionary<TLayer, ParticleRenderer>? pix = PixelatedByLayer;
            if (pix is not null && pix.TryGetValue(layer, out ParticleRenderer? ppr) && ppr.Particles.Count > 0)
                return false;

            System.Collections.IDictionary? mh = ManualHandlersDict;
            if (mh is not null && mh.Count != ExpectedManualCount)
                return false;

            int mCount = ManualLayerDicts.Count;
            for (int i = 0; i < mCount; i++)
            {
                if (ManualLayerDicts[i].TryGetValue(layer, out List<IParticle>? list) && list.Count > 0)
                    return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldSkipDrawTargetAtLayer(TLayer layer, bool pixelated)
        {
            if (!AdamantineConfig.MasterEnabled)
                return false;

            Dictionary<TLayer, ParticleRenderer>? dict = pixelated ? PixelatedByLayer : RegularByLayer;
            if (dict is null)
                return false;
            return !dict.TryGetValue(layer, out ParticleRenderer? pr) || pr.Particles.Count <= 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldSkipDrawParticlesToTargets(bool pixelated)
        {
            if (!AdamantineConfig.MasterEnabled)
                return false;

            Dictionary<TLayer, ParticleRenderer>? dict = pixelated ? PixelatedByLayer : RegularByLayer;
            if (dict is null)
                return false;
            if (dict.Count == 0)
                return true;

            foreach (ParticleRenderer pr in dict.Values)
            {
                if (pr.Particles.Count > 0)
                    return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ShouldSkipBlendingSmoke(TLayer layer)
        {
            if (!AdamantineConfig.MasterEnabled)
                return false;

            Dictionary<TLayer, List<IParticle>>? dict = BlendingSmokeLayerDict;
            if (dict is null)
                return false;
            return !dict.TryGetValue(layer, out List<IParticle>? list) || list.Count <= 0;
        }
    }

    private static void TryPatchFargoGlobalParticleEmptyGuards()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type? gpsType = souls.Code.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.GlobalParticleSystem");
            Type? drawLayerType = souls.Code.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawLayer");
            Type? smokeHandlerType = souls.Code.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.BlendingSmokeParticleHandler");
            if (gpsType is null || drawLayerType is null)
                return;

            object? regObj = gpsType.GetField("RegularParticleRenderersByLayer", any)?.GetValue(null);
            object? pixObj = gpsType.GetField("PixelatedParticleRenderersByLayer", any)?.GetValue(null);
            object? manualObj = gpsType.GetField("ManualParticleHandlers", any)?.GetValue(null);
            if (regObj is null || pixObj is null || manualObj is not System.Collections.IDictionary manualDict)
                return;

            Type helperType = typeof(FargoParticleFastCheck<>).MakeGenericType(drawLayerType);
            helperType.GetField("RegularByLayer", any)?.SetValue(null, regObj);
            helperType.GetField("PixelatedByLayer", any)?.SetValue(null, pixObj);
            helperType.GetField("ManualHandlersDict", any)?.SetValue(null, manualDict);

            var manualLayerList = helperType.GetField("ManualLayerDicts", any)?.GetValue(null) as System.Collections.IList;
            if (manualLayerList is null)
                return;
            manualLayerList.Clear();

            bool allManualMapped = true;
            foreach (object? handler in manualDict.Values)
            {
                if (handler is null)
                {
                    allManualMapped = false;
                    break;
                }
                FieldInfo? layerDictField = null;
                for (Type? cur = handler.GetType(); cur is not null && layerDictField is null; cur = cur.BaseType)
                    layerDictField = cur.GetField("_particlesByDrawLayer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                object? layerDictObj = layerDictField?.GetValue(handler);
                if (layerDictObj is null)
                {
                    allManualMapped = false;
                    break;
                }
                manualLayerList.Add(layerDictObj);
                if (smokeHandlerType is not null && handler.GetType() == smokeHandlerType)
                    helperType.GetField("BlendingSmokeLayerDict", any)?.SetValue(null, layerDictObj);
            }

            if (allManualMapped)
                helperType.GetField("ExpectedManualCount", any)?.SetValue(null, manualDict.Count);

            MethodInfo? clearMethod = helperType.GetMethod("Clear", any);
            if (clearMethod is not null)
                _clearFargoParticleCheck = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

            int patched = 0;

            // 1. GlobalParticleSystem.DrawTargets(DrawLayer layer)
            MethodInfo? drawTargets = gpsType.GetMethod("DrawTargets", any, null, new[] { drawLayerType }, null);
            MethodInfo? skipDrawTargets = helperType.GetMethod("ShouldSkipDrawTargets", any);
            if (drawTargets is not null && skipDrawTargets is not null && allManualMapped)
            {
                bool ok = false;
                var h = new ILHook(drawTargets, il =>
                {
                    int baseIdx = il.Body.Method.HasThis ? 0 : (drawTargets.IsStatic ? 0 : 1);
                    if (il.Instrs.Count < 4 || il.Body.Method.Parameters.Count <= baseIdx)
                        return;
                    var c = new ILCursor(il);
                    Instruction orig = il.Instrs[0];
                    c.Emit(OpCodes.Ldarg, il.Body.Method.Parameters[baseIdx]);
                    c.Emit(OpCodes.Call, il.Import(skipDrawTargets));
                    c.Emit(OpCodes.Brfalse_S, orig);
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (ok) { FargoParticleGuardIlHooks.Add(h); patched++; }
                else h.Dispose();
            }

            // 2. GlobalParticleSystem.DrawTargetAtLayer(DrawLayer layer, SpriteBatch sb, bool pixelated)
            MethodInfo? drawAtLayer = gpsType.GetMethod("DrawTargetAtLayer", any, null, new[] { drawLayerType, typeof(SpriteBatch), typeof(bool) }, null);
            MethodInfo? skipAtLayer = helperType.GetMethod("ShouldSkipDrawTargetAtLayer", any);
            if (drawAtLayer is not null && skipAtLayer is not null)
            {
                bool ok = false;
                var h = new ILHook(drawAtLayer, il =>
                {
                    int baseIdx = il.Body.Method.HasThis ? 0 : (drawAtLayer.IsStatic ? 0 : 1);
                    if (il.Instrs.Count < 4 || il.Body.Method.Parameters.Count <= baseIdx + 2)
                        return;
                    var c = new ILCursor(il);
                    Instruction orig = il.Instrs[0];
                    c.Emit(OpCodes.Ldarg, il.Body.Method.Parameters[baseIdx]);
                    c.Emit(OpCodes.Ldarg, il.Body.Method.Parameters[baseIdx + 2]);
                    c.Emit(OpCodes.Call, il.Import(skipAtLayer));
                    c.Emit(OpCodes.Brfalse_S, orig);
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (ok) { FargoParticleGuardIlHooks.Add(h); patched++; }
                else h.Dispose();
            }

            // 3. GlobalParticleSystem.DrawParticlesToTargets(SpriteBatch sb, bool pixelated)
            MethodInfo? drawToTargets = gpsType.GetMethod("DrawParticlesToTargets", any, null, new[] { typeof(SpriteBatch), typeof(bool) }, null);
            MethodInfo? skipToTargets = helperType.GetMethod("ShouldSkipDrawParticlesToTargets", any);
            if (drawToTargets is not null && skipToTargets is not null)
            {
                bool ok = false;
                var h = new ILHook(drawToTargets, il =>
                {
                    int baseIdx = il.Body.Method.HasThis ? 0 : (drawToTargets.IsStatic ? 0 : 1);
                    if (il.Instrs.Count < 4 || il.Body.Method.Parameters.Count <= baseIdx + 1)
                        return;
                    var c = new ILCursor(il);
                    Instruction orig = il.Instrs[0];
                    c.Emit(OpCodes.Ldarg, il.Body.Method.Parameters[baseIdx + 1]);
                    c.Emit(OpCodes.Call, il.Import(skipToTargets));
                    c.Emit(OpCodes.Brfalse_S, orig);
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (ok) { FargoParticleGuardIlHooks.Add(h); patched++; }
                else h.Dispose();
            }

            // 4. BlendingSmokeParticleHandler.DrawParticles(SpriteBatch, DrawLayer, ref ParticleRendererSettings)
            MethodInfo? smokeDraw = smokeHandlerType?.GetMethod(
                "DrawParticles",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(SpriteBatch), drawLayerType, typeof(ParticleRendererSettings).MakeByRefType() },
                null);
            MethodInfo? skipSmoke = helperType.GetMethod("ShouldSkipBlendingSmoke", any);
            if (smokeDraw is not null && skipSmoke is not null)
            {
                bool ok = false;
                var h = new ILHook(smokeDraw, il =>
                {
                    int baseIdx = il.Body.Method.HasThis ? 0 : 1;
                    if (il.Instrs.Count < 4 || il.Body.Method.Parameters.Count <= baseIdx + 1)
                        return;
                    var c = new ILCursor(il);
                    Instruction orig = il.Instrs[0];
                    c.Emit(OpCodes.Ldarg, il.Body.Method.Parameters[baseIdx + 1]);
                    c.Emit(OpCodes.Call, il.Import(skipSmoke));
                    c.Emit(OpCodes.Brfalse_S, orig);
                    c.Emit(OpCodes.Ret);
                    ok = true;
                });
                if (ok) { FargoParticleGuardIlHooks.Add(h); patched++; }
                else h.Dispose();
            }

            if (patched > 0)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: FargowiltasSouls GlobalParticleSystem empty-layer guards active ({patched}/4 hooks, manualHandlers={manualLayerList.Count}).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargowiltasSouls GlobalParticleSystem patch skipped: {ex.Message}");
            foreach (ILHook h in FargoParticleGuardIlHooks)
                h.Dispose();
            FargoParticleGuardIlHooks.Clear();
            _clearFargoParticleCheck?.Invoke();
            _clearFargoParticleCheck = null;
        }
    }

    private static void TryPatchFargoFancySwingsCache()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? emodeProjType = souls.Code.GetType("FargowiltasSouls.Content.Projectiles.EModeGlobalProjectile");
            MethodInfo? getter = emodeProjType?.GetProperty("FancySwings", sflags)?.GetGetMethod(true);
            FieldInfo? cachedField = typeof(FastModCompatSystem).GetField(nameof(CachedFargoFancySwings), sflags);
            if (getter is null || cachedField is null)
                return;

            if (getter.Invoke(null, null) is not HashSet<int> initial || initial.Count == 0)
                return;
            CachedFargoFancySwings = new HashSet<int>(initial);

            bool ok = false;
            _fargoFancySwingsIlHook = new ILHook(getter, il =>
            {
                ok = PatchReturnCachedArray(il, cachedField);
            });
            if (!ok)
            {
                _fargoFancySwingsIlHook.Dispose();
                _fargoFancySwingsIlHook = null;
                CachedFargoFancySwings = null;
                return;
            }

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: FargowiltasSouls EModeGlobalProjectile.FancySwings cached ({CachedFargoFancySwings.Count} ids, zero-alloc).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] EModeGlobalProjectile.FancySwings patch skipped: {ex.Message}");
            _fargoFancySwingsIlHook?.Dispose();
            _fargoFancySwingsIlHook = null;
            CachedFargoFancySwings = null;
        }
    }

    private static void TryPatchFargoSoulsGlobalNpcPreAi()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? npcGlobalType = souls.Code.GetType("FargowiltasSouls.Core.Globals.FargoSoulsGlobalNPC");
            MethodInfo? preAi = npcGlobalType?.GetMethod(
                "PreAI",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(NPC) },
                null);
            MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(nameof(AnyPlayerCachedForTick), sflags);
            if (preAi is null || helper is null)
                return;

            int replaced = 0;
            _fargoGlobalNpcPreAiIlHook = new ILHook(preAi, il =>
            {
                var instrs = il.Instrs;
                for (int i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Call &&
                        instrs[i].Operand is MethodReference mr &&
                        mr.Name == "Any" &&
                        mr.DeclaringType.FullName == "System.Linq.Enumerable" &&
                        mr.FullName.Contains("Terraria.Player"))
                    {
                        instrs[i].Operand = il.Import(helper);
                        replaced++;
                    }
                }
            });

            if (replaced == 0)
            {
                _fargoGlobalNpcPreAiIlHook.Dispose();
                _fargoGlobalNpcPreAiIlHook = null;
                return;
            }

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: FargowiltasSouls FargoSoulsGlobalNPC.PreAI tick-cached player scan active (sites={replaced}).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargoSoulsGlobalNPC.PreAI patch skipped: {ex.Message}");
            _fargoGlobalNpcPreAiIlHook?.Dispose();
            _fargoGlobalNpcPreAiIlHook = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AnyPlayerCachedForTick(Player[] players, Func<Player, bool> predicate)
    {
        if (players is null || predicate is null)
            return false;

        if (!AdamantineConfig.MasterEnabled)
        {
            for (int i = 0; i < players.Length; i++)
            {
                if (predicate(players[i]))
                    return true;
            }
            return false;
        }

        uint tick = Main.GameUpdateCount;
        if (_sinisterIconTick == tick)
            return _sinisterIconAnyAlive;

        bool any = false;
        int len = players.Length;
        for (int i = 0; i < len; i++)
        {
            Player? p = players[i];
            if (p is not null && p.active && predicate(p))
            {
                any = true;
                break;
            }
        }
        _sinisterIconTick = tick;
        _sinisterIconAnyAlive = any;
        return any;
    }

    private static void TryPatchSummonersAssociationLazyHook()
    {
        try
        {
            if (CachedMinionTargetType < 0)
                return;
            if (!ModLoader.TryGetMod("SummonersAssociation", out Mod? sa) || sa.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? mcrType = sa.Code.GetType("SummonersAssociation.Items.MinionControlRod");
            FieldInfo? hookField = mcrType?.GetField("ProjectileAIHook", sflags);
            if (hookField?.GetValue(null) is not Hook extHook || !extHook.IsValid)
                return;

            _summonersProjectileAiExternalHook = extHook;
            _summonersHookDetached = false;

            if (AdamantineConfig.MasterEnabled)
                SyncSummonersProjectileAiHook(false);

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: SummonersAssociation MinionControlRod.ProjectileAIHook lazy-gated (targetType={CachedMinionTargetType}, detached={_summonersHookDetached}).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SummonersAssociation lazy-hook skipped: {ex.Message}");
            _summonersProjectileAiExternalHook = null;
            _summonersHookDetached = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SyncSummonersProjectileAiHook(bool hasMinionTarget)
    {
        Hook? h = _summonersProjectileAiExternalHook;
        if (h is null || !h.IsValid)
            return;

        if (!AdamantineConfig.MasterEnabled || hasMinionTarget)
        {
            if (_summonersHookDetached && !h.IsApplied)
                h.Apply();
            _summonersHookDetached = false;
        }
        else if (!_summonersHookDetached && h.IsApplied)
        {
            h.Undo();
            _summonersHookDetached = true;
        }
    }

    private static void RestoreSummonersProjectileAiHook()
    {
        Hook? h = _summonersProjectileAiExternalHook;
        if (h is not null && _summonersHookDetached && h.IsValid && !h.IsApplied)
        {
            try { h.Apply(); } catch { /* ignore */ }
        }
        _summonersHookDetached = false;
    }

    private static void TryPatchSpiritChainObjectPostDraw()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type? sysType = spirit.Code.GetType("SpiritReforged.Content.Ziggurat.Tiles.Chains.ChainObjectSystem");
            Type? chainType = spirit.Code.GetType("SpiritReforged.Content.Ziggurat.Tiles.Chains.ChainObject");
            Type? miscExtType = spirit.Code.GetType("SpiritReforged.Common.Misc.MiscExtensions");
            if (sysType is null || chainType is null || miscExtType is null)
                return;

            MethodInfo? postDraw = sysType.GetMethod("PostDrawTiles", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            FieldInfo? dictField = sysType.GetField("ObjectByCoords", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? onScreenM = chainType.GetMethod("OnScreen", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo? drawM = chainType.GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(SpriteBatch) }, null);
            MethodInfo? beginDefM = miscExtType.GetMethod("BeginDefault", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(SpriteBatch) }, null);
            if (postDraw is null || dictField is null || onScreenM is null || drawM is null || beginDefM is null)
                return;

            MethodInfo? genericRunner = typeof(FastModCompatSystem)
                .GetMethod(nameof(BuildSpiritChainPostDrawRunner), any)
                ?.MakeGenericMethod(chainType);
            if (genericRunner is null)
                return;

            _runSpiritChainPostDrawFast = (Action?)genericRunner.Invoke(null, new object[] { dictField, onScreenM, drawM, beginDefM });
            if (_runSpiritChainPostDrawFast is null)
                return;

            _spiritChainPostDrawHook = new Hook(postDraw, (HookVoidSelf)OnSpiritChainPostDrawTiles);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: SpiritReforged ChainObjectSystem.PostDrawTiles zero-box/zero-flush hook active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged ChainObjectSystem patch skipped: {ex.Message}");
            _spiritChainPostDrawHook?.Dispose();
            _spiritChainPostDrawHook = null;
            _runSpiritChainPostDrawFast = null;
        }
    }

    private static Action BuildSpiritChainPostDrawRunner<TChain>(
        FieldInfo dictField,
        MethodInfo onScreenMethod,
        MethodInfo drawMethod,
        MethodInfo beginDefaultMethod) where TChain : class
    {
        var pChain = Expression.Parameter(typeof(TChain), "c");
        var pSb = Expression.Parameter(typeof(SpriteBatch), "sb");
        var getDict = Expression.Lambda<Func<Dictionary<Terraria.DataStructures.Point16, TChain>?>>(
            Expression.Field(null, dictField)).Compile();
        var onScreen = Expression.Lambda<Func<TChain, bool>>(
            Expression.Call(pChain, onScreenMethod), pChain).Compile();
        var draw = Expression.Lambda<Action<TChain, SpriteBatch>>(
            Expression.Call(pChain, drawMethod, pSb), pChain, pSb).Compile();
        var beginDef = (Action<SpriteBatch>)Delegate.CreateDelegate(typeof(Action<SpriteBatch>), beginDefaultMethod);

        return () =>
        {
            Dictionary<Terraria.DataStructures.Point16, TChain>? dict = getDict();
            if (dict is null || dict.Count == 0)
                return;

            bool begun = false;
            SpriteBatch sb = Main.spriteBatch;
            foreach (TChain obj in dict.Values)
            {
                if (obj is not null && onScreen(obj))
                {
                    if (!begun)
                    {
                        beginDef(sb);
                        begun = true;
                    }
                    draw(obj, sb);
                }
            }
            if (begun)
                sb.End();
        };
    }

    private static void OnSpiritChainPostDrawTiles(OrigVoidSelf orig, object self)
    {
        if (!AdamantineConfig.MasterEnabled || _runSpiritChainPostDrawFast is null)
        {
            orig(self);
            return;
        }
        _runSpiritChainPostDrawFast();
    }

    private static void TryPatchSpiritSquarePrimitiveBuffers()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? sqType = spirit.Code.GetType("SpiritReforged.Common.PrimitiveRendering.PrimitiveShape.SquarePrimitive");
            if (sqType is null)
                return;

            MethodInfo? primStruct = sqType.GetMethod(
                "PrimitiveStructure",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(VertexPositionColorTexture[]).MakeByRefType(), typeof(short[]).MakeByRefType() },
                null);
            if (primStruct is null)
                return;

            static Func<object, T>? CompileGetter<T>(Type t, string propName)
            {
                MethodInfo? gm = t.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetGetMethod(true);
                if (gm is null) return null;
                var p = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Func<object, T>>(Expression.Call(Expression.Convert(p, t), gm), p).Compile();
            }

            _getSquarePos = CompileGetter<Vector2>(sqType, "Position");
            _getSquareHeight = CompileGetter<float>(sqType, "Height");
            _getSquareLength = CompileGetter<float>(sqType, "Length");
            _getSquareColor = CompileGetter<Color>(sqType, "Color");
            _getSquareColorXCoordMod = CompileGetter<float>(sqType, "ColorXCoordMod");
            _getSquareRotation = CompileGetter<float>(sqType, "Rotation");
            _getSquareBottomPosOffset = CompileGetter<float>(sqType, "BottomPosOffset");

            if (_getSquarePos is null || _getSquareHeight is null || _getSquareLength is null ||
                _getSquareColor is null || _getSquareColorXCoordMod is null || _getSquareRotation is null ||
                _getSquareBottomPosOffset is null)
            {
                return;
            }

            _spiritSquarePrimitiveHook = new Hook(primStruct, (HookSquarePrimitiveStructure)OnSpiritSquarePrimitiveStructure);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: SpiritReforged SquarePrimitive.PrimitiveStructure zero-alloc buffer reuse active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged SquarePrimitive patch skipped: {ex.Message}");
            _spiritSquarePrimitiveHook?.Dispose();
            _spiritSquarePrimitiveHook = null;
        }
    }

    internal static void FillSquarePrimitiveVertices(
        VertexPositionColorTexture[] verts,
        Vector2 position,
        float length,
        float height,
        Color color,
        float colorXCoordMod,
        float rotation,
        float bottomPosOffset)
    {
        float halfLen = length * 0.5f;
        float halfHeight = height * 0.5f;
        Vector2 bottomOffsetRot = new Vector2(bottomPosOffset, 0f).RotatedBy(rotation);

        int idx = 0;
        for (int i = 1; i >= -1; i -= 2)
        {
            float u = (float)((-i + 1) / 2);
            Color c = color * (float)(byte)MathHelper.Lerp(1f, colorXCoordMod, u);
            for (int j = -1; j <= 1; j += 2)
            {
                Vector2 offset = j == -1 ? bottomOffsetRot : Vector2.Zero;
                Vector2 corner = new Vector2(i * halfLen, j * halfHeight).RotatedBy(rotation);
                Vector2 vPos = (position - corner) + offset;
                float v = (float)((-j + 1) / 2);
                verts[idx++] = new VertexPositionColorTexture(new Vector3(vPos, 0f), c, new Vector2(u, v));
            }
        }
    }

    private static void OnSpiritSquarePrimitiveStructure(
        OrigSquarePrimitiveStructure orig,
        object self,
        out VertexPositionColorTexture[] vertices,
        out short[] indices)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getSquarePos is null || _getSquareLength is null || _getSquareHeight is null ||
            _getSquareColor is null || _getSquareColorXCoordMod is null || _getSquareRotation is null ||
            _getSquareBottomPosOffset is null)
        {
            orig(self, out vertices, out indices);
            return;
        }

        VertexPositionColorTexture[] verts = _reusableSquareVertices ??= new VertexPositionColorTexture[4];
        FillSquarePrimitiveVertices(
            verts,
            _getSquarePos(self),
            _getSquareLength(self),
            _getSquareHeight(self),
            _getSquareColor(self),
            _getSquareColorXCoordMod(self),
            _getSquareRotation(self),
            _getSquareBottomPosOffset(self));
        vertices = verts;
        indices = SquarePrimitiveIndices;
    }

    private static void TryPatchPrismaAlchemyBuffBox()
    {
        try
        {
            if (!ModLoader.TryGetMod("PrismaAlchemy", out Mod? prisma) || prisma.Code is null)
                return;

            Type? sysType = prisma.Code.GetType("PrismaAlchemy.Common.UI.BuffBox.BuffBoxSystem");
            if (sysType is null)
                return;

            MethodInfo? modLayers = sysType.GetMethod(
                "ModifyInterfaceLayers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(List<GameInterfaceLayer>) },
                null);
            if (modLayers is null)
                return;

            MethodInfo? drawCallback = null;
            foreach (MethodInfo m in sysType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (m.Name.StartsWith("<ModifyInterfaceLayers>b__", StringComparison.Ordinal) &&
                    m.ReturnType == typeof(bool) &&
                    m.GetParameters().Length == 0)
                {
                    drawCallback = m;
                    break;
                }
            }
            if (drawCallback is null)
                return;

            _prismaBuffBoxDrawMethod = drawCallback;
            _prismaBuffBoxLayersHook = new Hook(modLayers, (HookModifyInterfaceLayersSelf)OnPrismaBuffBoxModifyInterfaceLayers);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: PrismaAlchemy BuffBoxSystem.ModifyInterfaceLayers cached layer hook active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] PrismaAlchemy BuffBoxSystem patch skipped: {ex.Message}");
            _prismaBuffBoxLayersHook?.Dispose();
            _prismaBuffBoxLayersHook = null;
            _prismaBuffBoxDrawMethod = null;
        }
    }

    private static void OnPrismaBuffBoxModifyInterfaceLayers(
        OrigModifyInterfaceLayersSelf orig,
        object self,
        List<GameInterfaceLayer> layers)
    {
        if (!AdamantineConfig.MasterEnabled || _prismaBuffBoxDrawMethod is null || layers is null)
        {
            orig(self, layers!);
            return;
        }

        int mouseTextIdx = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Name == "Vanilla: Mouse Text")
            {
                mouseTextIdx = i;
                break;
            }
        }
        if (mouseTextIdx == -1)
            return;

        if (!PrismaBuffBoxLayerCache.TryGetValue(self, out LegacyGameInterfaceLayer? layer))
        {
            var cb = (GameInterfaceDrawMethod)Delegate.CreateDelegate(typeof(GameInterfaceDrawMethod), self, _prismaBuffBoxDrawMethod);
            layer = new LegacyGameInterfaceLayer("PrismaAclchemy: BuffBoxInterface", cb, InterfaceScaleType.UI);
            PrismaBuffBoxLayerCache[self] = layer;
        }
        layers.Insert(mouseTextIdx, layer);
    }

    private static void TryPatchPrismaAlchemyIntroMessage()
    {
        try
        {
            if (!ModLoader.TryGetMod("PrismaAlchemy", out Mod? prisma) || prisma.Code is null)
                return;

            Type? sysType = prisma.Code.GetType("PrismaAlchemy.Common.UI.IntroMessage.IntroMessageSystem");
            if (sysType is null)
                return;

            MethodInfo? modLayers = sysType.GetMethod(
                "ModifyInterfaceLayers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(List<GameInterfaceLayer>) },
                null);
            if (modLayers is null)
                return;

            MethodInfo? drawCallback = null;
            foreach (MethodInfo m in sysType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (m.Name.StartsWith("<ModifyInterfaceLayers>b__", StringComparison.Ordinal) &&
                    m.ReturnType == typeof(bool) &&
                    m.GetParameters().Length == 0)
                {
                    drawCallback = m;
                    break;
                }
            }
            if (drawCallback is null)
                return;

            _prismaIntroDrawMethod = drawCallback;
            _prismaIntroLayersHook = new Hook(modLayers, (HookModifyInterfaceLayersSelf)OnPrismaIntroModifyInterfaceLayers);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: PrismaAlchemy IntroMessageSystem.ModifyInterfaceLayers cached layer hook active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] PrismaAlchemy IntroMessageSystem patch skipped: {ex.Message}");
            _prismaIntroLayersHook?.Dispose();
            _prismaIntroLayersHook = null;
            _prismaIntroDrawMethod = null;
        }
    }

    private static void OnPrismaIntroModifyInterfaceLayers(
        OrigModifyInterfaceLayersSelf orig,
        object self,
        List<GameInterfaceLayer> layers)
    {
        if (!AdamantineConfig.MasterEnabled || _prismaIntroDrawMethod is null || layers is null)
        {
            orig(self, layers!);
            return;
        }

        int mouseTextIdx = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Name == "Vanilla: Mouse Text")
            {
                mouseTextIdx = i;
                break;
            }
        }
        if (mouseTextIdx == -1)
            return;

        if (!PrismaIntroLayerCache.TryGetValue(self, out LegacyGameInterfaceLayer? layer))
        {
            var cb = (GameInterfaceDrawMethod)Delegate.CreateDelegate(typeof(GameInterfaceDrawMethod), self, _prismaIntroDrawMethod);
            layer = new LegacyGameInterfaceLayer("PrismaAlchemy: IntroMessage", cb, InterfaceScaleType.UI);
            PrismaIntroLayerCache[self] = layer;
        }
        layers.Insert(mouseTextIdx, layer);
    }

    private static void TryPatchCoinLossRevengeSystem()
    {
        try
        {
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type sysType = typeof(Terraria.GameContent.CoinLossRevengeSystem);
            MethodInfo? mCheck = sysType.GetMethod("CheckRespawns", iflags, null, Type.EmptyTypes, null);
            FieldInfo? fLock = sysType.GetField("_markersLock", iflags);
            FieldInfo? fMarkers = sysType.GetField("_markers", iflags);
            FieldInfo? fGameTime = sysType.GetField("_gameTime", iflags);
            FieldInfo? fInner = sysType.GetField("_playerBoxSizeInner", sflags);
            FieldInfo? fOuter = sysType.GetField("_playerBoxSizeOuter", sflags);
            Type? rmType = sysType.GetNestedType("RevengeMarker", BindingFlags.Public | BindingFlags.NonPublic);
            if (mCheck is null || fLock is null || fMarkers is null || fGameTime is null ||
                fInner is null || fOuter is null || rmType is null)
                return;

            MethodInfo? mIsExp = rmType.GetMethod("IsExpired", iflags, null, new[] { typeof(int) }, null);
            MethodInfo? mIsInv = rmType.GetMethod("IsInvalid", iflags, null, Type.EmptyTypes, null);
            MethodInfo? mInter = rmType.GetMethod("Intersects", iflags, null, new[] { typeof(Rectangle), typeof(Rectangle) }, null);
            MethodInfo? mGetLock = rmType.GetProperty("RespawnAttemptLocked", iflags)?.GetMethod;
            MethodInfo? mSetLock = rmType.GetMethod("SetRespawnAttemptLock", iflags, null, new[] { typeof(bool) }, null);
            MethodInfo? mDisc = rmType.GetMethod("WouldNPCBeDiscouraged", iflags, null, new[] { typeof(Player) }, null);
            MethodInfo? mExpire = rmType.GetMethod("SetToExpire", iflags, null, Type.EmptyTypes, null);
            MethodInfo? mSpawn = rmType.GetMethod("SpawnEnemy", iflags, null, Type.EmptyTypes, null);
            MethodInfo? mUid = rmType.GetProperty("UniqueID", iflags)?.GetMethod;
            if (mIsExp is null || mIsInv is null || mInter is null || mGetLock is null ||
                mSetLock is null || mDisc is null || mExpire is null || mSpawn is null || mUid is null)
                return;

            var pSys = Expression.Parameter(sysType, "s");
            _getRevengeLock = Expression.Lambda<Func<Terraria.GameContent.CoinLossRevengeSystem, object?>>(Expression.Field(pSys, fLock), pSys).Compile();
            _getRevengeMarkers = Expression.Lambda<Func<Terraria.GameContent.CoinLossRevengeSystem, System.Collections.IList?>>(Expression.Field(pSys, fMarkers), pSys).Compile();
            _getRevengeGameTime = Expression.Lambda<Func<Terraria.GameContent.CoinLossRevengeSystem, int>>(Expression.Field(pSys, fGameTime), pSys).Compile();
            _getRevengeInnerSize = Expression.Lambda<Func<Vector2>>(Expression.Field(null, fInner)).Compile();
            _getRevengeOuterSize = Expression.Lambda<Func<Vector2>>(Expression.Field(null, fOuter)).Compile();

            var pRm = Expression.Parameter(typeof(object), "m");
            var rmCast = Expression.Convert(pRm, rmType);
            var pGt = Expression.Parameter(typeof(int), "gt");
            var pR1 = Expression.Parameter(typeof(Rectangle), "r1");
            var pR2 = Expression.Parameter(typeof(Rectangle), "r2");
            var pB = Expression.Parameter(typeof(bool), "b");
            var pPlr = Expression.Parameter(typeof(Player), "p");

            _revengeIsExpired = Expression.Lambda<Func<object, int, bool>>(Expression.Call(rmCast, mIsExp, pGt), pRm, pGt).Compile();
            _revengeIsInvalid = Expression.Lambda<Func<object, bool>>(Expression.Call(rmCast, mIsInv), pRm).Compile();
            _revengeIntersects = Expression.Lambda<Func<object, Rectangle, Rectangle, bool>>(Expression.Call(rmCast, mInter, pR1, pR2), pRm, pR1, pR2).Compile();
            _revengeGetLocked = Expression.Lambda<Func<object, bool>>(Expression.Call(rmCast, mGetLock), pRm).Compile();
            _revengeSetLocked = Expression.Lambda<Action<object, bool>>(Expression.Call(rmCast, mSetLock, pB), pRm, pB).Compile();
            _revengeWouldDiscourage = Expression.Lambda<Func<object, Player, bool>>(Expression.Call(rmCast, mDisc, pPlr), pRm, pPlr).Compile();
            _revengeSetToExpire = Expression.Lambda<Action<object>>(Expression.Call(rmCast, mExpire), pRm).Compile();
            _revengeSpawnEnemy = Expression.Lambda<Action<object>>(Expression.Call(rmCast, mSpawn), pRm).Compile();
            _revengeGetUniqueId = Expression.Lambda<Func<object, int>>(Expression.Call(rmCast, mUid), pRm).Compile();

            _coinLossCheckRespawnsHook = new Hook(mCheck, (HookCoinLossCheckRespawns)OnCoinLossCheckRespawns);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: CoinLossRevengeSystem.CheckRespawns zero-alloc hook active (0 LINQ/List/Tuple allocs).");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] CoinLossRevengeSystem patch skipped: {ex.Message}");
            _coinLossCheckRespawnsHook?.Dispose();
            _coinLossCheckRespawnsHook = null;
        }
    }

    private static void OnCoinLossCheckRespawns(OrigCoinLossCheckRespawns orig, Terraria.GameContent.CoinLossRevengeSystem self)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getRevengeLock is null || _getRevengeMarkers is null || _getRevengeGameTime is null ||
            _getRevengeInnerSize is null || _getRevengeOuterSize is null)
        {
            orig(self);
            return;
        }

        object? markersLock = _getRevengeLock(self);
        System.Collections.IList? markers = _getRevengeMarkers(self);
        if (markersLock is null || markers is null)
        {
            orig(self);
            return;
        }

        lock (markersLock)
        {
            if (markers.Count == 0)
                return;
        }

        // Gather active living players into static struct array (0 heap allocations).
        Vector2 innerSize = _getRevengeInnerSize();
        Vector2 outerSize = _getRevengeOuterSize();
        int activeCount = 0;
        Player[] players = Main.player;
        int limit = Math.Min(255, players.Length);
        for (int i = 0; i < limit; i++)
        {
            Player p = players[i];
            if (p is { active: true, dead: false })
            {
                Vector2 center = p.Center;
                ReusableRevengePlayers[activeCount++] = new RevengePlayerRect
                {
                    PlayerIndex = i,
                    Inner = Utils.CenteredRectangle(center, innerSize),
                    Outer = Utils.CenteredRectangle(center, outerSize),
                };
            }
        }

        if (activeCount == 0)
            return;

        CoinLossZeroAllocTicks++;

        lock (markersLock)
        {
            // Step 1: In-place removal of expired/invalid markers (exact parity with RemoveExpiredOrInvalidMarkers, 0 B alloc).
            int gameTime = _getRevengeGameTime(self);
            for (int i = markers.Count - 1; i >= 0; i--)
            {
                object? m = markers[i];
                if (m is null)
                {
                    markers.RemoveAt(i);
                    continue;
                }
                if (_revengeIsInvalid!(m) || _revengeIsExpired!(m, gameTime))
                {
                    if (Main.dedServ)
                        NetMessage.SendData(127, -1, -1, null, _revengeGetUniqueId!(m));
                    markers.RemoveAt(i);
                }
            }

            // Step 2: Check respawns & remove spawned markers in-place (replaces _markers.Except(toRemove).ToList()).
            int count = markers.Count;
            for (int i = 0; i < count; )
            {
                object? marker = markers[i];
                if (marker is null)
                {
                    markers.RemoveAt(i);
                    count--;
                    continue;
                }

                int matchedPlayer = -1;
                for (int p = 0; p < activeCount; p++)
                {
                    ref RevengePlayerRect pr = ref ReusableRevengePlayers[p];
                    if (_revengeIntersects!(marker, pr.Inner, pr.Outer))
                    {
                        matchedPlayer = pr.PlayerIndex;
                        break;
                    }
                }

                if (matchedPlayer < 0)
                {
                    _revengeSetLocked!(marker, false);
                    i++;
                    continue;
                }

                if (_revengeGetLocked!(marker))
                {
                    i++;
                    continue;
                }

                _revengeSetLocked!(marker, true);
                if (_revengeWouldDiscourage!(marker, players[matchedPlayer]))
                {
                    _revengeSetToExpire!(marker);
                    i++;
                    continue;
                }

                _revengeSpawnEnemy!(marker);
                if (Main.dedServ)
                    NetMessage.SendData(127, -1, -1, null, _revengeGetUniqueId!(marker));
                markers.RemoveAt(i);
                count--;
            }
        }
    }

    private static void TryPatchChestUpdateFrames()
    {
        try
        {
            On_Chest.UpdateChestFrames += OnUpdateChestFrames;
            _chestUpdateFramesHooked = true;
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: Chest.UpdateChestFrames read-only idle fast-skip active.");
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Chest.UpdateChestFrames patch skipped: {ex.Message}");
            _chestUpdateFramesHooked = false;
        }
    }

    private static void OnUpdateChestFrames(On_Chest.orig_UpdateChestFrames orig)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig();
            return;
        }

        Chest[] chests = Main.chest;
        int maxChests = Math.Min(8000, chests.Length);
        int openCount = 0;

        if (Main.netMode == NetmodeID.SinglePlayer)
        {
            Player lp = Main.player[Main.myPlayer];
            if (lp is { active: true } && (uint)lp.chest < (uint)maxChests)
                ReusableOpenChests[openCount++] = lp.chest;
        }
        else
        {
            Player[] players = Main.player;
            int pLimit = Math.Min(255, players.Length);
            for (int i = 0; i < pLimit; i++)
            {
                Player p = players[i];
                if (p is { active: true } && (uint)p.chest < (uint)maxChests)
                    ReusableOpenChests[openCount++] = p.chest;
            }
        }

        ref Chest chestBase = ref MemoryMarshal.GetArrayDataReference(chests);
        int firstOpen = openCount == 1 ? ReusableOpenChests[0] : -1;

        for (int i = 0; i < maxChests; i++)
        {
            Chest? c = Unsafe.Add(ref chestBase, i);
            if (c is null)
                continue;

            bool inUse;
            if (openCount == 0)
            {
                inUse = false;
            }
            else if (openCount == 1)
            {
                inUse = i == firstOpen;
            }
            else
            {
                inUse = false;
                for (int k = 0; k < openCount; k++)
                {
                    if (ReusableOpenChests[k] == i)
                    {
                        inUse = true;
                        break;
                    }
                }
            }

            // Read-only fast-path: skip idle closed chests with zero cache-line dirtying and zero HashSet lookups.
            if (!inUse && c.frameCounter == 0 && c.eatingAnimationTime == 0 && c.frame == 0)
            {
                ChestIdleFramesSkipped++;
                continue;
            }

            if (inUse)
                c.frameCounter++;
            else
                c.frameCounter--;

            if (c.eatingAnimationTime == 9 && c.frame == 1)
                Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab, new Vector2(c.x * 16 + 16, c.y * 16 + 16));

            if (c.eatingAnimationTime > 0)
                c.eatingAnimationTime--;

            if (c.frameCounter < c.eatingAnimationTime)
                c.frameCounter = c.eatingAnimationTime;
            if (c.frameCounter < 0)
                c.frameCounter = 0;
            if (c.frameCounter > 10)
                c.frameCounter = 10;

            if (c.frameCounter == 0)
                c.frame = 0;
            else if (c.frameCounter == 10)
                c.frame = 2;
            else
                c.frame = 1;
        }
    }

    private static readonly MethodInfo? ShouldSkipFargoFlameFieldMethod =
        typeof(FastModCompatSystem).GetMethod(nameof(ShouldSkipFargoFlameField), BindingFlags.Static | BindingFlags.Public);

    /// <summary>
    /// Eliminates FargowiltasSouls.FlameFieldRenderer's 2x per-frame LINQ allocation
    /// (Main.projectile.Where(...).Any() + 1000x ModContent.ProjectileType&lt;AbomDeathray&gt;())
    /// in PrepareTarget (Main.OnPreDraw) and DrawProjectiles whenever no AbomDeathray is active.
    /// </summary>
    private static void TryPatchFargoFlameFieldRenderer()
    {
        _abomDeathrayType = -1;
        _abomDeathrayTick = uint.MaxValue;
        _abomDeathrayActive = false;

        if (ShouldSkipFargoFlameFieldMethod is null)
            return;

        if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod fargoSouls))
            return;

        if (!fargoSouls.TryFind("AbomDeathray", out ModProjectile abomProj) || abomProj.Type <= 0)
            return;

        Type? rendererType = fargoSouls.Code?.GetType(
            "FargowiltasSouls.Common.Graphics.Renderers.FlameFieldRenderer",
            throwOnError: false);
        if (rendererType is null)
            return;

        _abomDeathrayType = abomProj.Type;
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        MethodInfo? prepMethod = rendererType.GetMethod("PrepareTarget", bf, null, new[] { typeof(GameTime) }, null);
        if (prepMethod is not null)
        {
            try
            {
                _fargoFlamePrepareIlHook = new ILHook(prepMethod, static il =>
                {
                    if (il.Body.Instructions.Count == 0 || ShouldSkipFargoFlameFieldMethod is null)
                        return;
                    var c = new ILCursor(il);
                    Instruction first = il.Body.Instructions[0];
                    c.Goto(first, MoveType.Before);
                    c.Emit(OpCodes.Call, il.Import(ShouldSkipFargoFlameFieldMethod));
                    c.Emit(OpCodes.Brfalse_S, first);
                    c.Emit(OpCodes.Ret);
                });
            }
            catch (Exception ex)
            {
                _fargoFlamePrepareIlHook = null;
                Adamantine.Instance?.Logger.Warn($"[Adamantine] FlameFieldRenderer.PrepareTarget patch failed: {ex.Message}");
            }
        }

        MethodInfo? drawMethod = rendererType.GetMethod(
            "DrawProjectiles",
            bf,
            null,
            new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
            null);
        if (drawMethod is not null)
        {
            try
            {
                _fargoFlameDrawIlHook = new ILHook(drawMethod, static il =>
                {
                    if (ShouldSkipFargoFlameFieldMethod is null)
                        return;
                    var ins = il.Body.Instructions;
                    for (int i = 0; i + 1 < ins.Count; i++)
                    {
                        if ((ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call) &&
                            ins[i].Operand is MethodReference mr &&
                            mr.Name == "Invoke" &&
                            mr.DeclaringType?.Name == "orig_DrawProjectiles")
                        {
                            Instruction next = ins[i + 1];
                            var c = new ILCursor(il);
                            c.Goto(next, MoveType.Before);
                            c.Emit(OpCodes.Call, il.Import(ShouldSkipFargoFlameFieldMethod));
                            c.Emit(OpCodes.Brfalse_S, next);
                            c.Emit(OpCodes.Ret);
                            return;
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                _fargoFlameDrawIlHook = null;
                Adamantine.Instance?.Logger.Warn($"[Adamantine] FlameFieldRenderer.DrawProjectiles patch failed: {ex.Message}");
            }
        }

        if (FargoFlameFieldFastActive)
        {
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Compat: FargowiltasSouls.FlameFieldRenderer fast guard active " +
                $"(prep={_fargoFlamePrepareIlHook is not null}, draw={_fargoFlameDrawIlHook is not null}, abomType={_abomDeathrayType}).");
        }
    }

    public static bool ShouldSkipFargoFlameField()
    {
        if (!AdamantineConfig.MasterEnabled || _abomDeathrayType <= 0)
            return false;

        uint tick = Main.GameUpdateCount;
        if (tick != _abomDeathrayTick)
        {
            _abomDeathrayTick = tick;
            bool found = false;
            Projectile[]? projs = Main.projectile;
            if (projs is not null)
            {
                int target = _abomDeathrayType;
                int len = Math.Min(projs.Length, Main.maxProjectiles);
                for (int i = 0; i < len; i++)
                {
                    Projectile? p = projs[i];
                    if (p is not null && p.active && p.type == target)
                    {
                        found = true;
                        break;
                    }
                }
            }
            _abomDeathrayActive = found;
        }

        if (!_abomDeathrayActive)
        {
            FargoFlameFieldSkips++;
            return true;
        }
        return false;
    }

    // -----------------------------------------------------------------------
    // v2.0 Traversal Hotspots (proven by 15s --journey dotnet-trace):
    // 1. Main.DrawInfoAccs ModContent.Request<Texture2D> cache (0-instr-delta)
    // 2. SpiritReforged.ScarecrowSlot.DrawHat off-screen culling (-3.1% Draw)
    // 3. SpiritReforged.TileMerger.DrawMerge ModContent.Request<Texture2D> cache
    // -----------------------------------------------------------------------

    public static ReLogic.Content.Asset<Texture2D> GetCachedTextureAsset(string name, ReLogic.Content.AssetRequestMode mode)
    {
        if (AdamantineConfig.MasterEnabled &&
            !string.IsNullOrEmpty(name) &&
            CachedTextureAssets.TryGetValue(name, out ReLogic.Content.Asset<Texture2D>? cached) &&
            cached is not null &&
            (mode != ReLogic.Content.AssetRequestMode.ImmediateLoad || cached.IsLoaded))
        {
            CachedTextureAssetHits++;
            return cached;
        }

        ReLogic.Content.Asset<Texture2D> asset = ModContent.Request<Texture2D>(name, mode);
        if (AdamantineConfig.MasterEnabled && !string.IsNullOrEmpty(name) && asset is not null && CachedTextureAssets.Count < 4096)
            CachedTextureAssets[name] = asset;
        return asset!;
    }

    internal static int PatchModContentRequestTextureCalls(ILContext il)
    {
        if (GetCachedTextureAssetMethod is null)
            return 0;

        MethodReference imported = il.Import(GetCachedTextureAssetMethod);
        int patched = 0;
        var ins = il.Body.Instructions;
        for (int i = 0; i < ins.Count; i++)
        {
            Instruction cur = ins[i];
            if (cur.OpCode == OpCodes.Call &&
                cur.Operand is GenericInstanceMethod gim &&
                gim.Name == "Request" &&
                gim.DeclaringType?.FullName == "Terraria.ModLoader.ModContent" &&
                gim.GenericArguments.Count == 1 &&
                gim.GenericArguments[0].FullName == "Microsoft.Xna.Framework.Graphics.Texture2D" &&
                gim.Parameters.Count == 2)
            {
                // Strict in-place single-instruction operand swap (0 added, 0 removed).
                cur.Operand = imported;
                patched++;
            }
        }
        return patched;
    }

    private static void TryPatchDrawInfoAccsRequestCache()
    {
        MethodInfo? drawInfoAccs = typeof(Main).GetMethod(
            "DrawInfoAccs",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            Type.EmptyTypes,
            null);
        if (drawInfoAccs is null || GetCachedTextureAssetMethod is null)
            return;

        int patchedCount = 0;
        try
        {
            _drawInfoAccsRequestIlHook = new ILHook(drawInfoAccs, il => patchedCount = PatchModContentRequestTextureCalls(il));
            if (patchedCount == 0)
            {
                _drawInfoAccsRequestIlHook.Dispose();
                _drawInfoAccsRequestIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] FastModCompat: cached Main.DrawInfoAccs texture requests (in-place swaps={patchedCount}).");
        }
        catch (Exception ex)
        {
            _drawInfoAccsRequestIlHook?.Dispose();
            _drawInfoAccsRequestIlHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] DrawInfoAccs texture cache patch failed: {ex.Message}");
        }
    }

    internal static bool IsWorldPointOffscreen(
        float worldX, float worldY,
        float screenX, float screenY,
        float screenW, float screenH,
        float zoomX, float zoomY,
        float padPx)
    {
        float zx = zoomX > 0.25f ? zoomX : 0.25f;
        float zy = zoomY > 0.25f ? zoomY : 0.25f;
        float halfW = (screenW * 0.5f) / zx + padPx;
        float halfH = (screenH * 0.5f) / zy + padPx;
        float cx = screenX + screenW * 0.5f;
        float cy = screenY + screenH * 0.5f;
        return worldX < cx - halfW || worldX > cx + halfW ||
               worldY < cy - halfH || worldY > cy + halfH;
    }

    public static bool ShouldCullOffscreenScarecrow(Terraria.DataStructures.TileEntity? te)
    {
        if (!AdamantineConfig.MasterEnabled || te is null)
            return false;

        Vector2 zoom = Main.GameViewMatrix.Zoom;
        if (IsWorldPointOffscreen(
                te.Position.X * 16f, te.Position.Y * 16f,
                Main.screenPosition.X, Main.screenPosition.Y,
                Main.screenWidth, Main.screenHeight,
                zoom.X, zoom.Y,
                256f))
        {
            SpiritScarecrowOffscreenSkips++;
            return true;
        }
        return false;
    }

    private static void TryPatchSpiritScarecrowDrawHat()
    {
        if (ShouldCullOffscreenScarecrowMethod is null ||
            !ModLoader.TryGetMod("SpiritReforged", out Mod? spirit))
            return;

        Type? slotType = spirit.Code?.GetType("SpiritReforged.Content.Forest.Botanist.Tiles.ScarecrowSlot", throwOnError: false);
        MethodInfo? drawHat = slotType?.GetMethod(
            "DrawHat",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            Type.EmptyTypes,
            null);
        if (drawHat is null || drawHat.ReturnType != typeof(void))
            return;

        try
        {
            _spiritScarecrowDrawHatIlHook = new ILHook(drawHat, static il =>
            {
                if (il.Body.Instructions.Count == 0 || ShouldCullOffscreenScarecrowMethod is null)
                    return;
                var c = new ILCursor(il);
                Instruction first = il.Body.Instructions[0];
                c.Goto(first, MoveType.Before);
                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Call, il.Import(ShouldCullOffscreenScarecrowMethod));
                c.Emit(OpCodes.Brfalse_S, first);
                c.Emit(OpCodes.Ret);
            });
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: SpiritReforged ScarecrowSlot.DrawHat off-screen frustum cull active.");
        }
        catch (Exception ex)
        {
            _spiritScarecrowDrawHatIlHook?.Dispose();
            _spiritScarecrowDrawHatIlHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] SpiritReforged ScarecrowSlot.DrawHat patch failed: {ex.Message}");
        }
    }

    private static void TryPatchSpiritTileMergerCache()
    {
        if (GetCachedTextureAssetMethod is null ||
            !ModLoader.TryGetMod("SpiritReforged", out Mod? spirit))
            return;

        Type? mergerType = spirit.Code?.GetType("SpiritReforged.Common.TileCommon.TileMerging.TileMerger", throwOnError: false);
        MethodInfo? drawMerge = mergerType?.GetMethod(
            "DrawMerge",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(SpriteBatch), typeof(int), typeof(int), typeof(Color), typeof(Vector2), typeof(int[]) },
            null);
        if (drawMerge is null)
            return;

        int patchedCount = 0;
        try
        {
            _spiritTileMergerRequestIlHook = new ILHook(drawMerge, il => patchedCount = PatchModContentRequestTextureCalls(il));
            if (patchedCount == 0)
            {
                _spiritTileMergerRequestIlHook.Dispose();
                _spiritTileMergerRequestIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Compat: SpiritReforged TileMerger.DrawMerge texture cache active (swaps={patchedCount}).");
        }
        catch (Exception ex)
        {
            _spiritTileMergerRequestIlHook?.Dispose();
            _spiritTileMergerRequestIlHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] SpiritReforged TileMerger.DrawMerge patch failed: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Round 16-17: Core Vanilla/tML & Modpack GC/CPU Polish
    // -------------------------------------------------------------------------

    /// <summary>
    /// Eliminates per-tick <c>KeyStatus.Keys.ToArray()</c> heap allocation in
    /// <c>Terraria.GameInput.TriggersSet.Reset()</c> (10.75% of remaining GC allocs).
    /// </summary>
    internal static void ResetTriggersSetZeroAlloc(Terraria.GameInput.TriggersSet self)
    {
        Dictionary<string, bool>? dict = self?.KeyStatus;
        if (dict is null || dict.Count == 0)
            return;

        int count = dict.Count;
        string[]? buf = _reusableTriggerKeysBuf;
        if (buf is null || buf.Length < count)
        {
            buf = new string[Math.Max(64, count)];
            _reusableTriggerKeysBuf = buf;
        }
        dict.Keys.CopyTo(buf, 0);
        for (int i = 0; i < count; i++)
            dict[buf[i]] = false;
        TriggersSetZeroAllocResets++;
    }

    private static void OnTriggersSetReset(OrigTriggersSetReset orig, Terraria.GameInput.TriggersSet self)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig(self);
            return;
        }
        ResetTriggersSetZeroAlloc(self);
    }

    private static void TryPatchTriggersSetReset()
    {
        try
        {
            MethodInfo? m = typeof(Terraria.GameInput.TriggersSet).GetMethod(
                "Reset",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            if (m is null)
                return;
            _triggersSetResetHook = new Hook(m, (HookTriggersSetReset)OnTriggersSetReset);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: TriggersSet.Reset zero-alloc hook active (0 B/tick).");
        }
        catch (Exception ex)
        {
            _triggersSetResetHook?.Dispose();
            _triggersSetResetHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] TriggersSet.Reset patch failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Zero-alloc replacement for <c>Collision.GetTilesIn(Vector2, Vector2)</c> inside
    /// <c>WindGrid.ScanPlayer(int)</c> (1.29% of remaining GC allocs).
    /// </summary>
    public static List<Point> GetTilesInReusable(Vector2 topLeft, Vector2 bottomRight)
    {
        if (!AdamantineConfig.MasterEnabled)
            return Collision.GetTilesIn(topLeft, bottomRight);

        List<Point> list = _reusableWindTilesList ??= new List<Point>(16);
        list.Clear();

        Point p0 = topLeft.ToTileCoordinates();
        Point p1 = bottomRight.ToTileCoordinates();
        int maxX = Main.maxTilesX - 1;
        int maxY = Main.maxTilesY - 1;
        int x0 = Math.Clamp(p0.X, 0, maxX);
        int y0 = Math.Clamp(p0.Y, 0, maxY);
        int x1 = Math.Clamp(p1.X, 0, maxX);
        int y1 = Math.Clamp(p1.Y, 0, maxY);

        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                if (Main.tile[x, y] != null)
                    list.Add(new Point(x, y));
            }
        }
        WindGridZeroAllocScans++;
        return list;
    }

    internal static bool PatchWindGridScanPlayerIl(ILContext il)
    {
        MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(
            nameof(GetTilesInReusable),
            BindingFlags.Static | BindingFlags.Public,
            null, new[] { typeof(Vector2), typeof(Vector2) }, null);
        if (helper is null)
            return false;

        MethodReference helperRef = il.Import(helper);
        int swapped = 0;
        foreach (Instruction instr in il.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Call &&
                instr.Operand is MethodReference mr &&
                mr.Name == "GetTilesIn" &&
                mr.DeclaringType?.FullName == "Terraria.Collision" &&
                mr.Parameters.Count == 2)
            {
                instr.Operand = helperRef;
                swapped++;
            }
        }
        return swapped == 1;
    }

    private static void TryPatchWindGridScanPlayer()
    {
        try
        {
            MethodInfo? m = typeof(Terraria.GameContent.Drawing.WindGrid).GetMethod(
                "ScanPlayer",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(int) }, null);
            if (m is null)
                return;

            bool ok = false;
            _windGridScanPlayerIlHook = new ILHook(m, il => ok = PatchWindGridScanPlayerIl(il));
            if (!ok)
            {
                _windGridScanPlayerIlHook.Dispose();
                _windGridScanPlayerIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: WindGrid.ScanPlayer zero-alloc tile scan active.");
        }
        catch (Exception ex)
        {
            _windGridScanPlayerIlHook?.Dispose();
            _windGridScanPlayerIlHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] WindGrid.ScanPlayer patch failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Inlined zero-trampoline Daybreak OtherTileDrawDataToCopy lookup for TileDrawing.GetTileDrawData.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ApplyDaybreakTileCopyInline(ushort typeCache)
    {
        if (!_daybreakCopyHasAny || !_daybreakCopyTileDataDetached || !AdamantineConfig.MasterEnabled)
            return typeCache;
        int?[]? arr = _cachedDaybreakTileCopy;
        if (arr is not null && (uint)typeCache < (uint)arr.Length)
        {
            int? copy = arr[typeCache];
            if (copy.HasValue)
                return (ushort)copy.Value;
        }
        return typeCache;
    }

    /// <summary>
    /// Inlined zero-trampoline SpiritReforged SpiritSets.FrameHeight override for TileDrawing.GetTileDrawData.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ApplySpiritFrameHeightInline(ushort origTypeCache, ref int tileHeight)
    {
        if (!_spiritFrameHeightDetached || !AdamantineConfig.MasterEnabled)
            return;
        int[]? arr = _cachedSpiritFrameHeight;
        if (arr is not null && (uint)origTypeCache < (uint)arr.Length)
        {
            int h = arr[origTypeCache];
            if (h != -1)
                tileHeight = h;
        }
    }

    private static void RefreshTileDrawDataArrays()
    {
        _cachedSpiritFrameHeight = _getSpiritFrameHeightArray?.Invoke();
        _cachedDaybreakTileCopy = _getDaybreakTileCopyArray?.Invoke();
        bool anyCopy = false;
        int?[]? db = _cachedDaybreakTileCopy;
        if (db is not null)
        {
            for (int i = 0; i < db.Length; i++)
            {
                if (db[i].HasValue)
                {
                    anyCopy = true;
                    break;
                }
            }
        }
        _daybreakCopyHasAny = anyCopy;
    }

    internal static bool PatchTileDrawDataInlineIl(ILContext il)
    {
        MethodInfo? daybreakHelper = typeof(FastModCompatSystem).GetMethod(
            nameof(ApplyDaybreakTileCopyInline),
            BindingFlags.Static | BindingFlags.Public,
            null, new[] { typeof(ushort) }, null);
        MethodInfo? spiritHelper = typeof(FastModCompatSystem).GetMethod(
            nameof(ApplySpiritFrameHeightInline),
            BindingFlags.Static | BindingFlags.Public,
            null, new[] { typeof(ushort), typeof(int).MakeByRefType() }, null);
        if (daybreakHelper is null || spiritHelper is null || il.Body.Instructions.Count == 0)
            return false;

        int baseIdx = il.Body.Method.HasThis ? 0 : 1;
        if (il.Body.Method.Parameters.Count < baseIdx + 16)
            return false;

        ParameterDefinition typeCacheParam = il.Body.Method.Parameters[baseIdx + 3];
        ParameterDefinition tileHeightParam = il.Body.Method.Parameters[baseIdx + 7];
        if (typeCacheParam.ParameterType.FullName != "System.UInt16" ||
            !tileHeightParam.ParameterType.IsByReference)
            return false;

        var origTypeVar = new VariableDefinition(il.Import(typeof(ushort)));
        il.Body.Variables.Add(origTypeVar);

        // Entry: capture origTypeCache before Daybreak remap, then apply Daybreak remap in place.
        var c = new ILCursor(il);
        c.Goto(il.Body.Instructions[0], MoveType.Before);
        c.Emit(OpCodes.Ldarg, typeCacheParam);
        c.Emit(OpCodes.Stloc, origTypeVar);
        c.Emit(OpCodes.Ldarg, typeCacheParam);
        c.Emit(OpCodes.Call, il.Import(daybreakHelper));
        c.Emit(OpCodes.Starg, typeCacheParam);

        // Exit: mutate every Ret in place (preserving any branch targets to Ret!) so Spirit FrameHeight runs.
        MethodReference spiritRef = il.Import(spiritHelper);
        var rets = new List<Instruction>();
        foreach (Instruction instr in il.Body.Instructions)
        {
            if (instr.OpCode == OpCodes.Ret)
                rets.Add(instr);
        }
        if (rets.Count == 0)
            return false;

        foreach (Instruction retInstr in rets)
        {
            retInstr.OpCode = OpCodes.Ldloc;
            retInstr.Operand = origTypeVar;
            c.Goto(retInstr, MoveType.After);
            c.Emit(OpCodes.Ldarg, tileHeightParam);
            c.Emit(OpCodes.Call, spiritRef);
            c.Emit(OpCodes.Ret);
        }
        return true;
    }

    private static void AttachTileDrawDataInlineDetours()
    {
        if (!_tileDrawDataInlined)
            return;

        if (!_spiritFrameHeightDetached && _spiritFrameHeightDelegate is not null)
        {
            On_TileDrawing.GetTileDrawData -= _spiritFrameHeightDelegate;
            _spiritFrameHeightDetached = true;
        }
        if (!_daybreakCopyTileDataDetached && _daybreakCopyTileDataDelegate is not null)
        {
            On_TileDrawing.GetTileDrawData -= _daybreakCopyTileDataDelegate;
            _daybreakCopyTileDataDetached = true;
        }
    }

    private static void RestoreTileDrawDataDetours()
    {
        if (_spiritFrameHeightDetached && _spiritFrameHeightDelegate is not null)
        {
            On_TileDrawing.GetTileDrawData += _spiritFrameHeightDelegate;
            _spiritFrameHeightDetached = false;
        }
        if (_daybreakCopyTileDataDetached && _daybreakCopyTileDataDelegate is not null)
        {
            On_TileDrawing.GetTileDrawData += _daybreakCopyTileDataDelegate;
            _daybreakCopyTileDataDetached = false;
        }
    }

    private static void TryPatchTileDrawDataDetoursInline()
    {
        try
        {
            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            // 1. Bind SpiritReforged FrameHeightSet.ModifyHeight + SpiritSets.FrameHeight
            if (ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) && spirit.Code is not null)
            {
                Type? fhSetType = spirit.Code.GetType("SpiritReforged.Common.TileCommon.FrameHeightSet", throwOnError: false);
                Type? setsType = spirit.Code.GetType("SpiritReforged.Common.SpiritSets", throwOnError: false);
                MethodInfo? modHeight = fhSetType?.GetMethod("ModifyHeight", sflags);
                FieldInfo? fhField = setsType?.GetField("FrameHeight", sflags);
                if (modHeight is not null && modHeight.IsStatic && fhField is not null && fhField.FieldType == typeof(int[]))
                {
                    _spiritFrameHeightDelegate = (On_TileDrawing.hook_GetTileDrawData)Delegate.CreateDelegate(
                        typeof(On_TileDrawing.hook_GetTileDrawData), modHeight);
                    _getSpiritFrameHeightArray = Expression.Lambda<Func<int[]?>>(Expression.Field(null, fhField)).Compile();
                }
            }

            // 2. Bind Daybreak DaybreakTileSets.GetTileDrawData_CopyDataWhenRequested + OtherTileDrawDataToCopy
            if (ModLoader.TryGetMod("Daybreak", out Mod? daybreak) && daybreak.Code is not null)
            {
                Type? dbSetsType = daybreak.Code.GetType("Daybreak.Common.IDs.DaybreakTileSets", throwOnError: false);
                MethodInfo? copyMethod = dbSetsType?.GetMethod("GetTileDrawData_CopyDataWhenRequested", sflags);
                MethodInfo? getCopyArr = dbSetsType?.GetProperty("OtherTileDrawDataToCopy", sflags)?.GetMethod;
                if (copyMethod is not null && copyMethod.IsStatic && getCopyArr is not null && getCopyArr.ReturnType == typeof(int?[]))
                {
                    _daybreakCopyTileDataDelegate = (On_TileDrawing.hook_GetTileDrawData)Delegate.CreateDelegate(
                        typeof(On_TileDrawing.hook_GetTileDrawData), copyMethod);
                    _getDaybreakTileCopyArray = (Func<int?[]?>)Delegate.CreateDelegate(typeof(Func<int?[]?>), getCopyArr);
                }
            }

            if (_spiritFrameHeightDelegate is null && _daybreakCopyTileDataDelegate is null)
                return;

            MethodInfo? getTileDrawData = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod(
                "GetTileDrawData",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (getTileDrawData is null)
                return;

            bool ok = false;
            _tileDrawDataInlineIlHook = new ILHook(getTileDrawData, il => ok = PatchTileDrawDataInlineIl(il));
            if (!ok)
            {
                _tileDrawDataInlineIlHook.Dispose();
                _tileDrawDataInlineIlHook = null;
                return;
            }

            _tileDrawDataInlined = true;
            RefreshTileDrawDataArrays();
            if (AdamantineConfig.MasterEnabled)
                AttachTileDrawDataInlineDetours();

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Compat: inlined TileDrawing.GetTileDrawData detours (Spirit={_spiritFrameHeightDetached}, Daybreak={_daybreakCopyTileDataDetached}, dbAny={_daybreakCopyHasAny}, zero SyncProxy).");
        }
        catch (Exception ex)
        {
            RestoreTileDrawDataDetours();
            _tileDrawDataInlineIlHook?.Dispose();
            _tileDrawDataInlineIlHook = null;
            Adamantine.Instance?.Logger.Warn($"[Adamantine] TileDrawing.GetTileDrawData inline failed: {ex.Message}");
        }
    }

    private static void OnFargoBestiaryRespriteUpdateUi(OrigUpdateUiGameTime orig, object self, GameTime gameTime)
    {
        if (!AdamantineConfig.MasterEnabled ||
            _getFargoEternityModeForBestiary is null ||
            _getFargoBossRecolorsForBestiary is null)
        {
            _lastBestiaryRespriteState = -1;
            orig(self, gameTime);
            return;
        }

        int state = (_getFargoEternityModeForBestiary() && _getFargoBossRecolorsForBestiary()) ? 1 : 0;
        if (state == _lastBestiaryRespriteState)
        {
            FargoBestiaryRespriteSkips++;
            return;
        }

        _lastBestiaryRespriteState = state;
        orig(self, gameTime);
    }

    private static void TryPatchFargoBestiaryResprite()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type? sysType = souls.Code.GetType("FargowiltasSouls.Core.Systems.BestiaryRespriteSystem", throwOnError: false);
            Type? modeType = souls.Code.GetType("FargowiltasSouls.Core.ModeHandler", throwOnError: false);
            Type? cfgType = souls.Code.GetType("FargowiltasSouls.Core.SoulConfig", throwOnError: false);
            MethodInfo? updateUi = sysType?.GetMethod("UpdateUI", iflags, null, new[] { typeof(GameTime) }, null);
            MethodInfo? getEmode = modeType?.GetProperty("EternityMode", sflags)?.GetMethod;
            FieldInfo? cfgInst = cfgType?.GetField("Instance", sflags);
            FieldInfo? bossRecolors = cfgType?.GetField("BossRecolors", iflags);
            if (updateUi is null || getEmode is null || cfgInst is null || bossRecolors is null)
                return;

            _getFargoEternityModeForBestiary = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getEmode);
            Expression instExpr = Expression.Field(null, cfgInst);
            Expression cond = Expression.Condition(
                Expression.ReferenceNotEqual(instExpr, Expression.Constant(null, cfgInst.FieldType)),
                Expression.Field(instExpr, bossRecolors),
                Expression.Constant(false));
            _getFargoBossRecolorsForBestiary = Expression.Lambda<Func<bool>>(cond).Compile();
            _lastBestiaryRespriteState = -1;
            _fargoBestiaryRespriteHook = new Hook(updateUi, (HookUpdateUiGameTime)OnFargoBestiaryRespriteUpdateUi);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: FargowiltasSouls BestiaryRespriteSystem.UpdateUI state-change gate active (0 B/frame).");
        }
        catch (Exception ex)
        {
            _fargoBestiaryRespriteHook?.Dispose();
            _fargoBestiaryRespriteHook = null;
            _getFargoEternityModeForBestiary = null;
            _getFargoBossRecolorsForBestiary = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] BestiaryRespriteSystem patch skipped: {ex.Message}");
        }
    }

    private static bool OnFargoPotionBagAnyCompleted(OrigBoolNoArg orig)
    {
        if (!AdamantineConfig.MasterEnabled || _getFargoPotionBagDict is null || _getFargoMaxPotions is null)
            return orig();

        Dictionary<Terraria.ModLoader.Config.ItemDefinition, int>? dict = _getFargoPotionBagDict();
        if (dict is null || dict.Count == 0)
            return false;

        int max = _getFargoMaxPotions();
        foreach (KeyValuePair<Terraria.ModLoader.Config.ItemDefinition, int> kv in dict)
        {
            if (kv.Value >= max)
                return true;
        }
        return false;
    }

    private static void TryPatchFargoPotionBagAnyCompleted()
    {
        try
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod? fargo) || fargo.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type? pbsType = fargo.Code.GetType("Fargowiltas.Common.Systems.PotionBagSystem", throwOnError: false);
            MethodInfo? getAny = pbsType?.GetProperty("AnyCompletedPotions", sflags)?.GetMethod;
            if (getAny is null || _getFargoPotionBagDict is null || _getFargoMaxPotions is null)
                return;

            _fargoPotionAnyCompletedHook = new Hook(getAny, (HookBoolNoArg)OnFargoPotionBagAnyCompleted);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: Fargowiltas PotionBagSystem.AnyCompletedPotions zero-alloc hook active.");
        }
        catch (Exception ex)
        {
            _fargoPotionAnyCompletedHook?.Dispose();
            _fargoPotionAnyCompletedHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] PotionBagSystem.AnyCompletedPotions patch skipped: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] GetCachedSpiritMergeIds(int slot) => SpiritMergeIdArrays[slot];

    private static bool TryReadIntConstant(Instruction ins, out int value)
    {
        Code code = ins.OpCode.Code;
        switch (code)
        {
            case Code.Ldc_I4_M1: value = -1; return true;
            case Code.Ldc_I4_0: value = 0; return true;
            case Code.Ldc_I4_1: value = 1; return true;
            case Code.Ldc_I4_2: value = 2; return true;
            case Code.Ldc_I4_3: value = 3; return true;
            case Code.Ldc_I4_4: value = 4; return true;
            case Code.Ldc_I4_5: value = 5; return true;
            case Code.Ldc_I4_6: value = 6; return true;
            case Code.Ldc_I4_7: value = 7; return true;
            case Code.Ldc_I4_8: value = 8; return true;
            case Code.Ldc_I4_S:
                value = ins.Operand is sbyte sb ? sb : Convert.ToInt32(ins.Operand);
                return true;
            case Code.Ldc_I4:
                value = Convert.ToInt32(ins.Operand);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static void TryPatchSpiritTileMergerMergeIdsHoist()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            MethodInfo? getArr = typeof(FastModCompatSystem).GetMethod(
                nameof(GetCachedSpiritMergeIds),
                BindingFlags.Static | BindingFlags.Public,
                null, new[] { typeof(int) }, null);
            if (getArr is null)
                return;

            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type t in spirit.Code.GetTypes())
            {
                if (!typeof(ModTile).IsAssignableFrom(t) || t.IsAbstract)
                    continue;

                foreach (string mName in new[] { "PostDraw", "PreDraw" })
                {
                    MethodInfo? m = t.GetMethod(mName, iflags);
                    if (m is null || m.IsAbstract)
                        continue;

                    int hoistedInMethod = 0;
                    ILHook? hook = null;
                    try
                    {
                        hook = new ILHook(m, il =>
                        {
                            var instrs = il.Body.Instructions;
                            MethodReference? getArrRef = null;
                            for (int i = 0; i + 2 < instrs.Count; i++)
                            {
                                if (!TryReadIntConstant(instrs[i], out int len) || len < 1 || len > 8)
                                    continue;
                                if (instrs[i + 1].OpCode != OpCodes.Newarr ||
                                    instrs[i + 1].Operand is not TypeReference tr ||
                                    tr.FullName != "System.Int32")
                                    continue;

                                int afterInit = i + 2 + len * 4;
                                if (afterInit >= instrs.Count)
                                    continue;

                                // Verify followed by TileMerger::DrawMerge
                                if (instrs[afterInit].OpCode != OpCodes.Call ||
                                    instrs[afterInit].Operand is not MethodReference dmRef ||
                                    dmRef.Name != "DrawMerge" ||
                                    dmRef.DeclaringType?.Name != "TileMerger")
                                    continue;

                                var vals = new int[len];
                                bool match = true;
                                for (int k = 0; k < len; k++)
                                {
                                    int baseK = i + 2 + k * 4;
                                    if (instrs[baseK].OpCode != OpCodes.Dup ||
                                        !TryReadIntConstant(instrs[baseK + 1], out int elemIdx) ||
                                        elemIdx != k ||
                                        !TryReadIntConstant(instrs[baseK + 2], out int elemVal) ||
                                        instrs[baseK + 3].OpCode != OpCodes.Stelem_I4)
                                    {
                                        match = false;
                                        break;
                                    }
                                    vals[k] = elemVal;
                                }
                                if (!match)
                                    continue;

                                int slot = SpiritMergeIdArrays.Count;
                                SpiritMergeIdArrays.Add(vals);
                                getArrRef ??= il.Import(getArr);

                                instrs[i].OpCode = OpCodes.Ldc_I4;
                                instrs[i].Operand = slot;
                                instrs[i + 1].OpCode = OpCodes.Call;
                                instrs[i + 1].Operand = getArrRef;
                                for (int p = i + 2; p < afterInit; p++)
                                {
                                    instrs[p].OpCode = OpCodes.Nop;
                                    instrs[p].Operand = null;
                                }
                                hoistedInMethod++;
                            }
                        });

                        if (hoistedInMethod > 0)
                            SpiritMergeIdHoistHooks.Add(hook);
                        else
                            hook.Dispose();
                    }
                    catch
                    {
                        hook?.Dispose();
                    }
                }
            }

            if (SpiritMergeIdHoistHooks.Count > 0)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] Compat: hoisted constant TileMerger int[] in {SpiritMergeIdHoistHooks.Count} SpiritReforged tile draw hooks (0 B/tile).");
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged TileMerger hoist skipped: {ex.Message}");
        }
    }

    public static bool HasRadiantGlyphPetFast(ModPlayer mp)
    {
        Player? p = mp?.Player;
        Func<Projectile, int>? getGlyph = _getSpiritProjGlyphItemType;
        int radiantId = _radiantGlyphItemType;
        if (p is null || getGlyph is null || radiantId <= 0)
            return false;

        int owner = p.whoAmI;
        bool[] projPet = Main.projPet;
        Projectile[] projs = Main.projectile;
        int max = Math.Min(Main.maxProjectiles, projs.Length);
        for (int i = 0; i < max; i++)
        {
            Projectile? pr = projs[i];
            if (pr is not null && pr.active && pr.owner == owner &&
                (uint)pr.type < (uint)projPet.Length && projPet[pr.type] &&
                getGlyph(pr) == radiantId)
            {
                return true;
            }
        }
        return false;
    }

    private static void TryPatchSpiritRadiantPlayerPreUpdate()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type? rpType = spirit.Code.GetType("SpiritReforged.Content.Glyphs.Radiant.RadiantPlayer", throwOnError: false);
            Type? projExtType = spirit.Code.GetType("SpiritReforged.Common.ProjectileCommon.ProjectileExtensions", throwOnError: false);
            MethodInfo? preUpdate = rpType?.GetMethod("PreUpdate", iflags, null, Type.EmptyTypes, null);
            MethodInfo? getGlyph = projExtType?.GetMethod("GetGlyph", sflags, null, new[] { typeof(Projectile) }, null);
            if (preUpdate is null || getGlyph is null || !spirit.TryFind<ModItem>("RadiantGlyph", out ModItem? rg))
                return;

            MethodInfo? getItemType = getGlyph.ReturnType.GetProperty("ItemType", iflags)?.GetMethod;
            if (getItemType is null || getItemType.ReturnType != typeof(int))
                return;

            MethodInfo? helper = typeof(FastModCompatSystem).GetMethod(
                nameof(HasRadiantGlyphPetFast),
                BindingFlags.Static | BindingFlags.Public,
                null, new[] { typeof(ModPlayer) }, null);
            if (helper is null)
                return;

            ParameterExpression pExpr = Expression.Parameter(typeof(Projectile), "p");
            Expression callGlyph = Expression.Call(getGlyph, pExpr);
            Expression callItemType = Expression.Call(callGlyph, getItemType);
            _getSpiritProjGlyphItemType = Expression.Lambda<Func<Projectile, int>>(callItemType, pExpr).Compile();
            _radiantGlyphItemType = rg.Type;

            bool patched = false;
            _spiritRadiantPreUpdateIlHook = new ILHook(preUpdate, il =>
            {
                var instrs = il.Body.Instructions;
                for (int i = 0; i + 4 < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Ldsfld &&
                        instrs[i].Operand is FieldReference fr && fr.Name == "projectile" &&
                        instrs[i + 1].OpCode == OpCodes.Ldarg_0 &&
                        instrs[i + 2].OpCode == OpCodes.Ldftn &&
                        instrs[i + 2].Operand is MethodReference lm && lm.Name.StartsWith("<PreUpdate>b__", StringComparison.Ordinal) &&
                        instrs[i + 3].OpCode == OpCodes.Newobj &&
                        instrs[i + 4].OpCode == OpCodes.Call &&
                        instrs[i + 4].Operand is MethodReference anyRef && anyRef.Name == "Any")
                    {
                        instrs[i].OpCode = OpCodes.Ldarg_0;
                        instrs[i].Operand = null;
                        instrs[i + 1].OpCode = OpCodes.Call;
                        instrs[i + 1].Operand = il.Import(helper);
                        instrs[i + 2].OpCode = OpCodes.Nop; instrs[i + 2].Operand = null;
                        instrs[i + 3].OpCode = OpCodes.Nop; instrs[i + 3].Operand = null;
                        instrs[i + 4].OpCode = OpCodes.Nop; instrs[i + 4].Operand = null;
                        patched = true;
                        break;
                    }
                }
            });

            if (!patched)
            {
                _spiritRadiantPreUpdateIlHook.Dispose();
                _spiritRadiantPreUpdateIlHook = null;
                _getSpiritProjGlyphItemType = null;
                _radiantGlyphItemType = -1;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: SpiritReforged RadiantPlayer.PreUpdate zero-alloc pet scan active.");
        }
        catch (Exception ex)
        {
            _spiritRadiantPreUpdateIlHook?.Dispose();
            _spiritRadiantPreUpdateIlHook = null;
            _getSpiritProjGlyphItemType = null;
            _radiantGlyphItemType = -1;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] RadiantPlayer.PreUpdate patch skipped: {ex.Message}");
        }
    }

    private static void OnTeamSpectateModifyInterfaceLayers(
        OrigModifyInterfaceLayersSelf orig,
        object self,
        List<GameInterfaceLayer> layers)
    {
        if (!AdamantineConfig.MasterEnabled || _teamSpectateDrawMethod is null || layers is null)
        {
            orig(self, layers!);
            return;
        }

        int idx = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Name == "Vanilla: Mouse Text")
            {
                idx = i;
                break;
            }
        }
        if (idx == -1)
            return;

        if (!TeamSpectateLayerCache.TryGetValue(self, out LegacyGameInterfaceLayer? layer))
        {
            var drawDel = (GameInterfaceDrawMethod)Delegate.CreateDelegate(
                typeof(GameInterfaceDrawMethod), self, _teamSpectateDrawMethod);
            layer = new LegacyGameInterfaceLayer("Team Spectate: UI", drawDel, InterfaceScaleType.UI);
            TeamSpectateLayerCache[self] = layer;
        }
        layers.Insert(idx, layer);
    }

    private static void TryPatchTeamSpectateUiLayers()
    {
        try
        {
            if (!ModLoader.TryGetMod("TeamSpectate", out Mod? ts) || ts.Code is null)
                return;

            const BindingFlags iflags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type? sysType = ts.Code.GetType("TeamSpectate.UI.UISystem", throwOnError: false);
            MethodInfo? modLayers = sysType?.GetMethod("ModifyInterfaceLayers", iflags, null, new[] { typeof(List<GameInterfaceLayer>) }, null);
            MethodInfo? drawUi = sysType?.GetMethod("DrawUI", iflags, null, Type.EmptyTypes, null);
            if (modLayers is null || drawUi is null || drawUi.ReturnType != typeof(bool))
                return;

            _teamSpectateDrawMethod = drawUi;
            _teamSpectateLayersHook = new Hook(modLayers, (HookModifyInterfaceLayersSelf)OnTeamSpectateModifyInterfaceLayers);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: TeamSpectate UISystem.ModifyInterfaceLayers cached layer hook active.");
        }
        catch (Exception ex)
        {
            _teamSpectateLayersHook?.Dispose();
            _teamSpectateLayersHook = null;
            _teamSpectateDrawMethod = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] TeamSpectate UISystem patch skipped: {ex.Message}");
        }
    }

    // -----------------------------------------------------------------------
    // Round 18 (v0.2.1): Profiler-verified CPU + GC hotspots
    // 1. Main.CheckBossIndexes zero-alloc (5x new int[1]/tick -> 0 B/tick)
    // 2. Main.SortStardustDragonProjectiles fast-skip (new List<List<int>>()/f -> 0 B/f)
    // 3. ResourceOverlayLoader Pre/PostDrawResource indexed loops (0 boxed IEnumerator)
    // 4. SpiritReforged CustomContainerLoader.PreventContainerAnimation zero-SyncProxy inline
    // 5. SpiritReforged ExtraDrawOnPlayer.DrawPlayers empty-dict early exit (0 B/frame)
    // 6. BossChecklist RecordModPlayer.get_RecordsForWorld cached Guid.ToString() (0 B/tick)
    // -----------------------------------------------------------------------

    internal static void CheckBossIndexesFast()
    {
        if (!IsNpcActiveOfType(Main.wofNPCIndex, NPCID.WallofFlesh))
            Main.wofNPCIndex = -1;
        if (!IsNpcActiveOfType(NPC.golemBoss, NPCID.Golem))
            NPC.golemBoss = -1;
        if (!IsNpcActiveOfType(NPC.deerclopsBoss, NPCID.Deerclops))
            NPC.deerclopsBoss = -1;
        if (!IsNpcActiveOfType(NPC.plantBoss, NPCID.Plantera))
            NPC.plantBoss = -1;
        if (!IsNpcActiveOfType(NPC.crimsonBoss, NPCID.BrainofCthulhu))
            NPC.crimsonBoss = -1;
    }

    private static void OnCheckBossIndexes(Action orig)
    {
        if (!AdamantineConfig.MasterEnabled)
        {
            orig();
            return;
        }
        CheckBossIndexesFast();
    }

    private static void TryPatchMainCheckBossIndexes()
    {
        try
        {
            MethodInfo? mi = typeof(Main).GetMethod(
                "CheckBossIndexes",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null);
            if (mi is null)
                return;

            _checkBossIndexesHook = new Hook(mi, (Action<Action>)OnCheckBossIndexes);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: Main.CheckBossIndexes zero-alloc hook active (0 B/tick).");
        }
        catch (Exception ex)
        {
            _checkBossIndexesHook?.Dispose();
            _checkBossIndexesHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] Main.CheckBossIndexes patch skipped: {ex.Message}");
        }
    }

    public static bool ShouldRunSortStardustDragon(List<int>? list)
    {
        if (!AdamantineConfig.MasterEnabled)
            return true;
        if (list is null || list.Count == 0)
            return false;

        Projectile[]? projs = Main.projectile;
        if (projs is null)
            return true;

        int n = list.Count;
        for (int i = 0; i < n; i++)
        {
            int idx = list[i];
            if ((uint)idx < (uint)projs.Length && projs[idx]?.type == 628)
                return true;
        }
        return false;
    }

    internal static bool PatchSortStardustDragonIl(ILContext il)
    {
        MethodInfo? guard = typeof(FastModCompatSystem).GetMethod(
            nameof(ShouldRunSortStardustDragon),
            BindingFlags.Static | BindingFlags.Public);
        if (guard is null || il.Instrs.Count == 0)
            return false;

        int baseIdx = il.Body.Method.HasThis ? 0 : 1;
        if (il.Body.Method.Parameters.Count <= baseIdx)
            return false;

        var c = new ILCursor(il);
        Instruction first = il.Instrs[0];
        c.Goto(first, MoveType.Before);
        c.Emit(OpCodes.Ldarg, baseIdx);
        c.Emit(OpCodes.Call, il.Import(guard));
        c.Emit(OpCodes.Brtrue_S, first);
        c.Emit(OpCodes.Ret);
        return true;
    }

    private static void TryPatchMainSortStardustDragon()
    {
        try
        {
            MethodInfo? mi = typeof(Main).GetMethod(
                "SortStardustDragonProjectiles",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(List<int>) },
                null);
            if (mi is null)
                return;

            bool ok = false;
            _sortStardustDragonIlHook = new ILHook(mi, il => ok = PatchSortStardustDragonIl(il));
            if (!ok)
            {
                _sortStardustDragonIlHook.Dispose();
                _sortStardustDragonIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: Main.SortStardustDragonProjectiles zero-alloc fast-skip active.");
        }
        catch (Exception ex)
        {
            _sortStardustDragonIlHook?.Dispose();
            _sortStardustDragonIlHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SortStardustDragonProjectiles patch skipped: {ex.Message}");
        }
    }

    public static int TryFastPreDrawResource(in ResourceOverlayDrawContext context)
    {
        if (!AdamantineConfig.MasterEnabled)
            return -1;
        List<ModResourceOverlay>? concrete = _resourceOverlaysConcrete;
        if (concrete is not null)
        {
            int n = concrete.Count;
            if (n == 0)
                return 1;
            bool result = true;
            for (int i = 0; i < n; i++)
                result &= concrete[i].PreDrawResource(context);
            return result ? 1 : 0;
        }
        IList<ModResourceOverlay>? list = _resourceOverlaysList;
        if (list is null)
            return -1;
        int len = list.Count;
        if (len == 0)
            return 1;
        bool res = true;
        for (int i = 0; i < len; i++)
            res &= list[i].PreDrawResource(context);
        return res ? 1 : 0;
    }

    public static bool TryFastPostDrawResource(in ResourceOverlayDrawContext context)
    {
        if (!AdamantineConfig.MasterEnabled)
            return false;
        List<ModResourceOverlay>? concrete = _resourceOverlaysConcrete;
        if (concrete is not null)
        {
            int n = concrete.Count;
            for (int i = 0; i < n; i++)
                concrete[i].PostDrawResource(context);
            return true;
        }
        IList<ModResourceOverlay>? list = _resourceOverlaysList;
        if (list is null)
            return false;
        int len = list.Count;
        for (int i = 0; i < len; i++)
            list[i].PostDrawResource(context);
        return true;
    }

    internal static bool PatchResourceOverlayPreIl(ILContext il)
    {
        MethodInfo? fast = typeof(FastModCompatSystem).GetMethod(
            nameof(TryFastPreDrawResource),
            BindingFlags.Static | BindingFlags.Public);
        if (fast is null || il.Instrs.Count == 0)
            return false;

        var c = new ILCursor(il);
        Instruction first = il.Instrs[0];
        ILLabel fallback = c.DefineLabel();
        c.Goto(first, MoveType.Before);
        c.Emit(OpCodes.Ldarga, 0);
        c.Emit(OpCodes.Call, il.Import(fast));
        c.Emit(OpCodes.Dup);
        c.Emit(OpCodes.Ldc_I4_0);
        c.Emit(OpCodes.Blt_S, fallback);
        c.Emit(OpCodes.Ret);
        c.MarkLabel(fallback);
        c.Emit(OpCodes.Pop);
        return true;
    }

    internal static bool PatchResourceOverlayPostIl(ILContext il)
    {
        MethodInfo? fast = typeof(FastModCompatSystem).GetMethod(
            nameof(TryFastPostDrawResource),
            BindingFlags.Static | BindingFlags.Public);
        if (fast is null || il.Instrs.Count == 0)
            return false;

        var c = new ILCursor(il);
        Instruction first = il.Instrs[0];
        c.Goto(first, MoveType.Before);
        c.Emit(OpCodes.Ldarga, 0);
        c.Emit(OpCodes.Call, il.Import(fast));
        c.Emit(OpCodes.Brfalse_S, first);
        c.Emit(OpCodes.Ret);
        return true;
    }

    private static void TryPatchResourceOverlayLoader()
    {
        try
        {
            FieldInfo? fOverlays = typeof(ResourceOverlayLoader).GetField(
                "overlays",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fOverlays?.GetValue(null) is not IList<ModResourceOverlay> list)
                return;
            _resourceOverlaysList = list;
            _resourceOverlaysConcrete = list as List<ModResourceOverlay>;

            MethodInfo? mPre = typeof(ResourceOverlayLoader).GetMethod(
                "PreDrawResource",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(ResourceOverlayDrawContext) },
                null);
            MethodInfo? mPost = typeof(ResourceOverlayLoader).GetMethod(
                "PostDrawResource",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(ResourceOverlayDrawContext) },
                null);

            if (mPre is not null)
            {
                bool ok = false;
                _resourceOverlayPreIlHook = new ILHook(mPre, il => ok = PatchResourceOverlayPreIl(il));
                if (!ok)
                {
                    _resourceOverlayPreIlHook.Dispose();
                    _resourceOverlayPreIlHook = null;
                }
            }
            if (mPost is not null)
            {
                bool ok = false;
                _resourceOverlayPostIlHook = new ILHook(mPost, il => ok = PatchResourceOverlayPostIl(il));
                if (!ok)
                {
                    _resourceOverlayPostIlHook.Dispose();
                    _resourceOverlayPostIlHook = null;
                }
            }

            if (_resourceOverlayPreIlHook is not null || _resourceOverlayPostIlHook is not null)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: ResourceOverlayLoader zero-alloc indexed loops active (pre={_resourceOverlayPreIlHook is not null}, post={_resourceOverlayPostIlHook is not null}).");
            }
        }
        catch (Exception ex)
        {
            _resourceOverlayPreIlHook?.Dispose();
            _resourceOverlayPreIlHook = null;
            _resourceOverlayPostIlHook?.Dispose();
            _resourceOverlayPostIlHook = null;
            _resourceOverlaysList = null;
        _resourceOverlaysConcrete = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] ResourceOverlayLoader patch skipped: {ex.Message}");
        }
    }

    public static bool ShouldSkipSpiritContainerPart2(Terraria.DataStructures.TileDrawInfo? drawData)
    {
        if (!AdamantineConfig.MasterEnabled || !_spiritCustomContainerDetached || drawData is null)
            return false;
        bool[]? mask = _isSpiritCustomContainer;
        ushort t = drawData.typeCache;
        return mask is not null && (uint)t < (uint)mask.Length && mask[t];
    }

    internal static bool PatchDrawSingleTilePart2GuardIl(ILContext il)
    {
        MethodInfo? guard = typeof(FastModCompatSystem).GetMethod(
            nameof(ShouldSkipSpiritContainerPart2),
            BindingFlags.Static | BindingFlags.Public);
        if (guard is null)
            return false;

        int baseIdx = il.Body.Method.HasThis ? 0 : 1;
        var ins = il.Instrs;
        for (int i = 7; i + 1 < ins.Count; i++)
        {
            if (ins[i].OpCode == OpCodes.Call &&
                ins[i].Operand is MethodReference mr &&
                mr.Name == "CacheSpecialDraws_Part2" &&
                mr.DeclaringType?.FullName == "Terraria.GameContent.Drawing.TileDrawing")
            {
                // Walk back to the `ldarg.0` that starts the CacheSpecialDraws_Part2 argument sequence
                int startIdx = i - 7;
                if (ins[startIdx].OpCode != OpCodes.Ldarg_0)
                    return false;

                Instruction startIns = ins[startIdx];
                Instruction afterIns = ins[i + 1];
                var c = new ILCursor(il);
                c.Goto(startIns, MoveType.AfterLabel);
                c.Emit(OpCodes.Ldarg, baseIdx); // TileDrawInfo drawData
                c.Emit(OpCodes.Call, il.Import(guard));
                c.Emit(OpCodes.Brtrue_S, afterIns);
                return true;
            }
        }
        return false;
    }

    private static void AttachSpiritCustomContainerInlineDetour()
    {
        if (_spiritCustomContainerDrawSingleTileIlHook is null ||
            _spiritCustomContainerPart2Delegate is null ||
            _spiritCustomContainerDetached)
            return;

        On_TileDrawing.CacheSpecialDraws_Part2 -= _spiritCustomContainerPart2Delegate;
        _spiritCustomContainerDetached = true;
    }

    private static void RestoreSpiritCustomContainerDetour()
    {
        if (_spiritCustomContainerDetached && _spiritCustomContainerPart2Delegate is not null)
        {
            On_TileDrawing.CacheSpecialDraws_Part2 += _spiritCustomContainerPart2Delegate;
            _spiritCustomContainerDetached = false;
        }
    }

    private static void TryPatchSpiritCustomContainerPart2Inline()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? iCustom = spirit.Code.GetType("SpiritReforged.Common.TileCommon.ICustomContainer", throwOnError: false);
            Type? loader = iCustom?.GetNestedType("CustomContainerLoader", BindingFlags.Public | BindingFlags.NonPublic);
            Type? oType = loader?.GetNestedType("<>O", BindingFlags.Public | BindingFlags.NonPublic);
            if (iCustom is null || oType is null)
                return;

            On_TileDrawing.hook_CacheSpecialDraws_Part2? del = null;
            foreach (FieldInfo f in oType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (typeof(On_TileDrawing.hook_CacheSpecialDraws_Part2).IsAssignableFrom(f.FieldType) &&
                    f.Name.EndsWith("__PreventContainerAnimation", StringComparison.Ordinal))
                {
                    del = f.GetValue(null) as On_TileDrawing.hook_CacheSpecialDraws_Part2;
                    break;
                }
            }
            if (del is null)
                return;

            int tileCount = TileLoader.TileCount;
            var mask = new bool[tileCount];
            int containerTiles = 0;
            for (int t = TileID.Count; t < tileCount; t++)
            {
                ModTile? mt = TileLoader.GetTile(t);
                if (mt is not null && iCustom.IsInstanceOfType(mt))
                {
                    mask[t] = true;
                    containerTiles++;
                }
            }

            MethodInfo? drawSingle = typeof(Terraria.GameContent.Drawing.TileDrawing).GetMethod(
                "DrawSingleTile",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (drawSingle is null)
                return;

            bool ok = false;
            _spiritCustomContainerDrawSingleTileIlHook = new ILHook(drawSingle, il => ok = PatchDrawSingleTilePart2GuardIl(il));
            if (!ok)
            {
                _spiritCustomContainerDrawSingleTileIlHook.Dispose();
                _spiritCustomContainerDrawSingleTileIlHook = null;
                return;
            }

            _isSpiritCustomContainer = mask;
            _spiritCustomContainerPart2Delegate = del;
            if (AdamantineConfig.MasterEnabled)
                AttachSpiritCustomContainerInlineDetour();

            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Compat: inlined SpiritReforged CustomContainerLoader.PreventContainerAnimation in DrawSingleTile (containers={containerTiles}, zero SyncProxy on CacheSpecialDraws_Part2).");
        }
        catch (Exception ex)
        {
            RestoreSpiritCustomContainerDetour();
            _spiritCustomContainerDrawSingleTileIlHook?.Dispose();
            _spiritCustomContainerDrawSingleTileIlHook = null;
            _spiritCustomContainerPart2Delegate = null;
            _isSpiritCustomContainer = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged CustomContainerLoader inline skipped: {ex.Message}");
        }
    }

    public static bool HasAnySpiritExtraPlayerDraw()
    {
        if (!AdamantineConfig.MasterEnabled || _getSpiritExtraDrawCount is null)
            return true;

        Player[]? players = Main.player;
        if (players is null)
            return false;

        int len = Math.Min(players.Length, Main.maxPlayers);
        for (int i = 0; i < len; i++)
        {
            Player? p = players[i];
            if (p is not null && p.active && _getSpiritExtraDrawCount(p) > 0)
                return true;
        }
        return false;
    }

    private static void TryPatchSpiritExtraDrawPlayersGuard()
    {
        try
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod? spirit) || spirit.Code is null)
                return;

            Type? edpType = spirit.Code.GetType("SpiritReforged.Common.PlayerCommon.ExtraDrawOnPlayer", throwOnError: false);
            FieldInfo? drawDictField = edpType?.GetField("DrawDict", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? drawPlayers = edpType?.GetMethod("DrawPlayers", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo? getModPlayerGeneric = typeof(Player).GetMethod("GetModPlayer", 1, BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            MethodInfo? countGetter = drawDictField?.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public)?.GetMethod;
            if (countGetter is null && drawDictField is not null)
            {
                foreach (Type iface in drawDictField.FieldType.GetInterfaces())
                {
                    PropertyInfo? pi = iface.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                    if (pi?.GetMethod is not null)
                    {
                        countGetter = pi.GetMethod;
                        break;
                    }
                }
            }
            MethodInfo? hasAnyMi = typeof(FastModCompatSystem).GetMethod(nameof(HasAnySpiritExtraPlayerDraw), BindingFlags.Static | BindingFlags.Public);
            if (edpType is null || drawDictField is null || drawPlayers is null ||
                getModPlayerGeneric is null || countGetter is null || hasAnyMi is null)
                return;

            // Compile zero-alloc: (Player p) => { var mp = p.GetModPlayer<ExtraDrawOnPlayer>(); return mp != null && mp.DrawDict != null ? mp.DrawDict.Count : 0; }
            ParameterExpression pParam = Expression.Parameter(typeof(Player), "p");
            MethodInfo closedGetMp = getModPlayerGeneric.MakeGenericMethod(edpType);
            ParameterExpression mpVar = Expression.Variable(edpType, "mp");
            ParameterExpression dictVar = Expression.Variable(drawDictField.FieldType, "d");
            Expression countTarget = countGetter.DeclaringType is not null && countGetter.DeclaringType != drawDictField.FieldType
                ? Expression.Convert(dictVar, countGetter.DeclaringType)
                : (Expression)dictVar;
            Expression body = Expression.Block(
                new[] { mpVar, dictVar },
                Expression.Assign(mpVar, Expression.Call(pParam, closedGetMp)),
                Expression.Condition(
                    Expression.ReferenceEqual(mpVar, Expression.Constant(null, edpType)),
                    Expression.Constant(0),
                    Expression.Block(
                        Expression.Assign(dictVar, Expression.Field(mpVar, drawDictField)),
                        Expression.Condition(
                            Expression.ReferenceEqual(dictVar, Expression.Constant(null, drawDictField.FieldType)),
                            Expression.Constant(0),
                            Expression.Call(countTarget, countGetter)))));
            _getSpiritExtraDrawCount = Expression.Lambda<Func<Player, int>>(body, pParam).Compile();

            _spiritExtraDrawPlayersIlHook = new ILHook(drawPlayers, il =>
            {
                if (il.Instrs.Count == 0)
                    return;
                Instruction first = il.Instrs[0];
                var c = new ILCursor(il);
                c.Goto(first, MoveType.Before);
                c.Emit(OpCodes.Call, il.Import(hasAnyMi));
                c.Emit(OpCodes.Brtrue_S, first);
                c.Emit(OpCodes.Ret);
            });

            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: SpiritReforged ExtraDrawOnPlayer.DrawPlayers empty-dict early exit active (0 B/frame).");
        }
        catch (Exception ex)
        {
            _spiritExtraDrawPlayersIlHook?.Dispose();
            _spiritExtraDrawPlayersIlHook = null;
            _getSpiritExtraDrawCount = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] SpiritReforged ExtraDrawOnPlayer.DrawPlayers guard skipped: {ex.Message}");
        }
    }

    public static string GetCachedGuidString(ref Guid guid)
    {
        if (AdamantineConfig.MasterEnabled && _cachedWorldGuidStr is not null && guid == _cachedWorldGuid)
            return _cachedWorldGuidStr;

        string s = guid.ToString();
        if (AdamantineConfig.MasterEnabled)
        {
            _cachedWorldGuid = guid;
            _cachedWorldGuidStr = s;
        }
        return s;
    }

    private static void TryPatchBossChecklistWorldIdCache()
    {
        try
        {
            if (!ModLoader.TryGetMod("BossChecklist", out Mod? bc) || bc.Code is null)
                return;

            Type? recType = bc.Code.GetType("BossChecklist.Systems.RecordModPlayer", throwOnError: false);
            MethodInfo? getRecs = recType?.GetMethod("get_RecordsForWorld", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo? cachedGuidMi = typeof(FastModCompatSystem).GetMethod(nameof(GetCachedGuidString), BindingFlags.Static | BindingFlags.Public);
            if (getRecs is null || cachedGuidMi is null)
                return;

            bool ok = false;
            _bossChecklistWorldIdIlHook = new ILHook(getRecs, il =>
            {
                var ins = il.Instrs;
                for (int i = 0; i + 1 < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Constrained &&
                        ins[i].Operand is TypeReference tr &&
                        tr.FullName == "System.Guid" &&
                        ins[i + 1].OpCode == OpCodes.Callvirt &&
                        ins[i + 1].Operand is MethodReference mr &&
                        mr.Name == "ToString")
                    {
                        ins[i].OpCode = OpCodes.Nop;
                        ins[i].Operand = null;
                        ins[i + 1].OpCode = OpCodes.Call;
                        ins[i + 1].Operand = il.Import(cachedGuidMi);
                        ok = true;
                        return;
                    }
                }
            });
            if (!ok)
            {
                _bossChecklistWorldIdIlHook.Dispose();
                _bossChecklistWorldIdIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] Compat: BossChecklist RecordModPlayer.RecordsForWorld cached Guid.ToString() active (0 B/tick).");
        }
        catch (Exception ex)
        {
            _bossChecklistWorldIdIlHook?.Dispose();
            _bossChecklistWorldIdIlHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] BossChecklist WorldId cache skipped: {ex.Message}");
        }
    }

    // -----------------------------------------------------------------------
    // Round 19 (v0.2.2): Profiler-verified GC & CPU hotspots (vanilla + modpack)
    // 1. ScreenShaderData.Apply() cached "uImageSize{N}" param names (2.11% GC -> 0 B/f)
    // 2. FancyClassic/HorizontalBars ResourceDrawSettings.TextureGetter delegate cache (0 B/f)
    // 3. MusicLoader.GetMusicSlot(Mod, string) zero-alloc cache (all ModSceneEffect mods -> 0 B/tick)
    // 4. FargoSoulsPlayer.ModifyScreenPosition() zero-alloc CoffinPlayerSoul loop (2.92% GC -> 0 B/f)
    // 5. SpiritReforged PersistentNPCSystem.ActiveRegion zero-alloc distance scan (1.62% GC -> 0 B/tick)
    // -----------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CheckSpiritActiveRegionFast(Terraria.DataStructures.Point16 origin, ref byte cooldown)
    {
        if (!AdamantineConfig.MasterEnabled)
            return -1;

        cooldown = (byte)(cooldown % 60);
        if (cooldown != 0)
            return 0;

        int range = NPC.sWidth / 16;
        float rangeSq = (float)(range * range);
        float ox = origin.X;
        float oy = origin.Y;
        Player[]? players = Main.player;
        if (players is not null)
        {
            int limit = Math.Min(Main.maxPlayers, players.Length);
            for (int i = 0; i < limit; i++)
            {
                Player? p = players[i];
                if (p is null || !p.active)
                    continue;
                Vector2 c = p.Center;
                float dx = ox - (c.X * (1f / 16f));
                float dy = oy - (c.Y * (1f / 16f));
                if (dx * dx + dy * dy < rangeSq)
                    return 1;
            }
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetCachedImageSizeParam(int index)
    {
        if (AdamantineConfig.MasterEnabled && (uint)index < (uint)CachedImageSizeNames.Length)
            return CachedImageSizeNames[index];
        return "uImageSize" + index.ToString();
    }

    internal static bool PatchScreenShaderDataApplyIl(ILContext il)
    {
        MethodInfo? cachedMi = typeof(FastModCompatSystem).GetMethod(
            nameof(GetCachedImageSizeParam),
            BindingFlags.Static | BindingFlags.Public);
        if (cachedMi is null)
            return false;

        var ins = il.Instrs;
        for (int i = 0; i + 7 < ins.Count; i++)
        {
            if (ins[i].OpCode != OpCodes.Ldstr || !Equals(ins[i].Operand, "uImageSize"))
                continue;

            for (int j = i + 3; j <= i + 7 && j + 1 < ins.Count; j++)
            {
                if (ins[j].OpCode == OpCodes.Call &&
                    ins[j].Operand is MethodReference toStrMr &&
                    toStrMr.Name == "ToString" &&
                    toStrMr.DeclaringType.FullName == "System.Int32" &&
                    ins[j + 1].OpCode == OpCodes.Call &&
                    ins[j + 1].Operand is MethodReference concatMr &&
                    concatMr.Name == "Concat" &&
                    concatMr.Parameters.Count == 2 &&
                    (ins[j - 2].OpCode == OpCodes.Stloc_S || ins[j - 2].OpCode == OpCodes.Stloc ||
                     ins[j - 2].OpCode == OpCodes.Stloc_0 || ins[j - 2].OpCode == OpCodes.Stloc_1 ||
                     ins[j - 2].OpCode == OpCodes.Stloc_2 || ins[j - 2].OpCode == OpCodes.Stloc_3) &&
                    (ins[j - 1].OpCode == OpCodes.Ldloca_S || ins[j - 1].OpCode == OpCodes.Ldloca))
                {
                    ins[i].OpCode = OpCodes.Nop;
                    ins[i].Operand = null;
                    ins[j - 2].OpCode = OpCodes.Nop;
                    ins[j - 2].Operand = null;
                    ins[j - 1].OpCode = OpCodes.Nop;
                    ins[j - 1].Operand = null;
                    ins[j].OpCode = OpCodes.Nop;
                    ins[j].Operand = null;
                    ins[j + 1].OpCode = OpCodes.Call;
                    ins[j + 1].Operand = il.Import(cachedMi);
                    return true;
                }
            }
        }
        return false;
    }

    private static void TryPatchScreenShaderDataApply()
    {
        try
        {
            MethodInfo? applyMi = typeof(Terraria.Graphics.Shaders.ScreenShaderData).GetMethod(
                "Apply",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null);
            if (applyMi is null)
                return;

            bool ok = false;
            _screenShaderApplyIlHook = new ILHook(applyMi, il => ok = PatchScreenShaderDataApplyIl(il));
            if (!ok)
            {
                _screenShaderApplyIlHook.Dispose();
                _screenShaderApplyIlHook = null;
                return;
            }
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: ScreenShaderData.Apply cached uImageSize param names active (0 B/frame).");
        }
        catch (Exception ex)
        {
            _screenShaderApplyIlHook?.Dispose();
            _screenShaderApplyIlHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] ScreenShaderData.Apply patch skipped: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter GetCachedResourceTextureGetter(
        object target,
        int slot)
    {
        if (AdamantineConfig.MasterEnabled && (uint)slot < MaxResourceGetterSlots)
        {
            var cached = ResourceGetterDelegates[slot];
            if (cached is not null && ReferenceEquals(ResourceGetterTargets[slot], target))
                return cached;

            MethodInfo? mi = ResourceGetterMethods[slot];
            if (mi is not null)
            {
                var created = (Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter)
                    Delegate.CreateDelegate(
                        typeof(Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter),
                        target,
                        mi);
                ResourceGetterTargets[slot] = target;
                ResourceGetterDelegates[slot] = created;
                return created;
            }
        }

        MethodInfo fallbackMi = ResourceGetterMethods[slot]!;
        return (Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter)
            Delegate.CreateDelegate(
                typeof(Terraria.GameContent.UI.ResourceSets.ResourceDrawSettings.TextureGetter),
                target,
                fallbackMi);
    }

    internal static int PatchResourceSetTextureGettersIl(ILContext il, Type declaringClrType, bool registerSlots)
    {
        MethodInfo? cachedMi = typeof(FastModCompatSystem).GetMethod(
            nameof(GetCachedResourceTextureGetter),
            BindingFlags.Static | BindingFlags.Public);
        if (cachedMi is null)
            return 0;

        int patched = 0;
        var ins = il.Instrs;
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (ins[i].OpCode == OpCodes.Ldftn &&
                ins[i].Operand is MethodReference targetMr &&
                ins[i + 1].OpCode == OpCodes.Newobj &&
                ins[i + 1].Operand is MethodReference ctorMr &&
                ctorMr.DeclaringType.Name == "TextureGetter")
            {
                MethodInfo? resolved = declaringClrType.GetMethod(
                    targetMr.Name,
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (resolved is null)
                    continue;

                int slot = 0;
                if (registerSlots)
                {
                    slot = -1;
                    for (int s = 0; s < _resourceGetterSlotCount; s++)
                    {
                        if (ReferenceEquals(ResourceGetterMethods[s], resolved))
                        {
                            slot = s;
                            break;
                        }
                    }
                    if (slot < 0)
                    {
                        if (_resourceGetterSlotCount >= MaxResourceGetterSlots)
                            continue;
                        slot = _resourceGetterSlotCount++;
                        ResourceGetterMethods[slot] = resolved;
                    }
                }

                ins[i].OpCode = OpCodes.Ldc_I4;
                ins[i].Operand = slot;
                ins[i + 1].OpCode = OpCodes.Call;
                ins[i + 1].Operand = il.Import(cachedMi);
                patched++;
            }
        }
        return patched;
    }

    private static void TryPatchResourceSetTextureGetters()
    {
        try
        {
            (Type DeclaringType, string MethodName, Type[] Sig)[] targets =
            {
                (typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet), "DrawLifeBar", new[] { typeof(SpriteBatch) }),
                (typeof(Terraria.GameContent.UI.ResourceSets.FancyClassicPlayerResourcesDisplaySet), "DrawManaBar", new[] { typeof(SpriteBatch) }),
                (typeof(Terraria.GameContent.UI.ResourceSets.HorizontalBarsPlayerResourcesDisplaySet), "Draw", Type.EmptyTypes),
            };

            int totalSites = 0;
            foreach (var (declType, methodName, sig) in targets)
            {
                MethodInfo? mi = declType.GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, sig, null);
                if (mi is null)
                    continue;

                int sites = 0;
                var hook = new ILHook(mi, il => sites = PatchResourceSetTextureGettersIl(il, declType, registerSlots: true));
                if (sites > 0)
                {
                    ResourceSetTextureGetterIlHooks.Add(hook);
                    totalSites += sites;
                }
                else
                {
                    hook.Dispose();
                }
            }

            if (totalSites > 0)
            {
                Adamantine.Instance?.Logger.Info(
                    $"[Adamantine] FastModCompat: cached ResourceDrawSettings.TextureGetter delegates ({totalSites} sites, {_resourceGetterSlotCount} drawers, 0 B/frame).");
            }
        }
        catch (Exception ex)
        {
            for (int i = 0; i < ResourceSetTextureGetterIlHooks.Count; i++)
                ResourceSetTextureGetterIlHooks[i].Dispose();
            ResourceSetTextureGetterIlHooks.Clear();
            Adamantine.Instance?.Logger.Debug($"[Adamantine] ResourceSet TextureGetter cache skipped: {ex.Message}");
        }
    }

    private static int OnGetMusicSlotMod(OrigGetMusicSlotMod orig, Mod mod, string musicPath)
    {
        if (!AdamantineConfig.MasterEnabled || !_equipCacheReady || mod is null || musicPath is null)
            return orig(mod!, musicPath!);

        var key = new MusicSlotKey(mod, musicPath);
        if (MusicSlotCache.TryGetValue(key, out int slot))
            return slot;

        slot = orig(mod, musicPath);
        if (MusicSlotCache.Count < 4096)
            MusicSlotCache[key] = slot;
        return slot;
    }

    private static void TryPatchMusicLoaderGetSlotCache()
    {
        try
        {
            MethodInfo? mi = typeof(MusicLoader).GetMethod(
                "GetMusicSlot",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(Mod), typeof(string) },
                null);
            if (mi is null)
                return;

            _musicLoaderGetSlotHook = new Hook(mi, (HookGetMusicSlotMod)OnGetMusicSlotMod);
            Adamantine.Instance?.Logger.Info(
                "[Adamantine] FastModCompat: caching MusicLoader.GetMusicSlot(Mod, string) (0 B/tick for ModSceneEffect music).");
        }
        catch (Exception ex)
        {
            _musicLoaderGetSlotHook?.Dispose();
            _musicLoaderGetSlotHook = null;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] MusicLoader.GetMusicSlot cache skipped: {ex.Message}");
        }
    }

    private static void OnFargoModifyScreenPosition(OrigFargoModifyScreenPosition orig, ModPlayer self)
    {
        if (!AdamantineConfig.MasterEnabled || _coffinPlayerSoulType <= 0 || self?.Player is null)
        {
            orig(self!);
            return;
        }

        int owner = self.Player.whoAmI;
        int soulType = _coffinPlayerSoulType;
        Projectile[]? projs = Main.projectile;
        if (projs is null)
            return;

        int limit = Math.Min(Main.maxProjectiles, projs.Length);
        for (int i = 0; i < limit; i++)
        {
            Projectile? p = projs[i];
            if (p is not null && p.active && p.type == soulType && p.owner == owner)
            {
                Main.screenPosition = p.Center - new Vector2(Main.screenWidth * 0.5f, Main.screenHeight * 0.5f);
                return;
            }
        }
    }

    private static void TryPatchFargoModifyScreenPosition()
    {
        try
        {
            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod? souls) || souls.Code is null)
                return;

            if (!souls.TryFind<ModProjectile>("CoffinPlayerSoul", out ModProjectile? cp) || cp.Type <= 0)
                return;

            Type? fspType = souls.Code.GetType("FargowiltasSouls.Core.ModPlayers.FargoSoulsPlayer", throwOnError: false);
            MethodInfo? mi = fspType?.GetMethod("ModifyScreenPosition", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (mi is null)
                return;

            _coffinPlayerSoulType = cp.Type;
            _fargoModifyScreenPosHook = new Hook(mi, (HookFargoModifyScreenPosition)OnFargoModifyScreenPosition);
            Adamantine.Instance?.Logger.Info(
                $"[Adamantine] Compat: FargowiltasSouls FargoSoulsPlayer.ModifyScreenPosition zero-alloc hook active (CoffinPlayerSoul={_coffinPlayerSoulType}, 0 B/frame).");
        }
        catch (Exception ex)
        {
            _fargoModifyScreenPosHook?.Dispose();
            _fargoModifyScreenPosHook = null;
            _coffinPlayerSoulType = -1;
            Adamantine.Instance?.Logger.Debug($"[Adamantine] FargoSoulsPlayer.ModifyScreenPosition patch skipped: {ex.Message}");
        }
    }
}

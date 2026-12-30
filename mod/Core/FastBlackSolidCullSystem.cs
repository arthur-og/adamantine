#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Culls strictly pitch-black (RGB=0), 4-side-occluded solid vanilla and safe modded opaque terrain
/// tiles during the solid pass of TileDrawing.Draw.
///
/// Primary path (zero trampoline): in-place ILHook right after TileDrawing.IsTileDrawLayerSolid
/// inside TileDrawing.Draw checks LightMap._colors FIRST (3 cycles on lit tiles, zero TileData
/// reads) and skips DrawTile_LiquidBehindTile, TileLoader.PreDraw, the 50-way switch, DrawSingleTile
/// (including Calamity's GlowMaskTileRender), and TileLoader.PostDraw when zero GlobalTile draw
/// hooks are registered.
/// Fallback path: On_TileDrawing.DrawSingleTile (also LightMap-first) if any GlobalTile overrides
/// PreDraw/PostDraw or if the ILHook fails to match.
/// </summary>
public sealed class FastBlackSolidCullSystem : ModSystem
{
    private const uint PitchBlackPacked = 0xFF000000u;
    internal const byte CullBitAllowed = 0x01;
    internal const byte CullBitSpelunker = 0x02;
    internal const byte CullBitDanger = 0x04;
    internal const byte CullBitBiomeSight = 0x08;

    private static readonly MethodInfo? ShouldSkipMethod =
        typeof(FastBlackSolidCullSystem).GetMethod(nameof(ShouldSkipSolidTileInDraw), BindingFlags.Static | BindingFlags.Public);

    private static ILHook? _tileDrawCullHook;
    private static bool _drawSingleTileHooked;
    private static bool _zeroGlobalTileDrawHooks;
    private static bool _ilPatchApplied;

    private static byte[]? _cullMask;
    private static bool[]? _opaqueNeighborType;
    private static bool _hasGlobalSpelunkHook;
    private static bool _hasGlobalDangerHook;
    private static bool _hasGlobalBiomeSightHook;
    private static Assembly? _spiritAssembly;
    private static bool _spiritDrawOrderActive;
    private static bool _spiritWindActive;
    private static bool _spiritRoastActive;
    private static bool _spiritBotanistActive;
    private static bool _spiritChristmasActive;
    private static bool _spiritVanillaMergeActive;
    private static bool _fargoShadowChestActive;
    private static readonly int ModTileBaseInterfaceCount = typeof(ModTile).GetInterfaces().Length;

    // Hoisted per-pass state (populated in OnPreDrawTiles for zero per-tile config/grid overhead)
    private static bool _passSolidActive;
    private static bool _canCullThisFrame;
    private static byte _passActiveBuffMask;
    private static bool _frameGuardInitialized;
    private static int _passAx;
    private static int _passAy;
    private static int _passAw;
    private static int _passAh;
    private static Vector3[]? _passColors;
    private static int _passMapH;
    private static float _passGb;
    private static int _passMaxX2;
    private static int _passMaxY2;
    private static int _passSurfaceSeamMin;
    private static int _passSurfaceSeamMax;

    internal static bool TileDrawIlCullActive => _ilPatchApplied && _zeroGlobalTileDrawHooks;
    internal static int ModdedCullableTileTypes { get; private set; }
    internal static long CulledTiles { get; private set; }
    internal static long DrawnTiles { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        AdamantineConfig.RefreshCachedFlags();
        LightMapAccess.EnsureInitialized();
        _cullMask = null;
        _opaqueNeighborType = null;
        _hasGlobalSpelunkHook = false;
        _hasGlobalDangerHook = false;
        _hasGlobalBiomeSightHook = false;
        _spiritAssembly = null;
        _spiritDrawOrderActive = false;
        _spiritWindActive = false;
        _spiritRoastActive = false;
        _spiritBotanistActive = false;
        _spiritChristmasActive = false;
        _spiritVanillaMergeActive = false;
        _fargoShadowChestActive = false;
        ModdedCullableTileTypes = 0;
        _zeroGlobalTileDrawHooks = false;
        _ilPatchApplied = false;
        _drawSingleTileHooked = false;
        _passSolidActive = false;
        _canCullThisFrame = false;
        _passActiveBuffMask = 0;
        _frameGuardInitialized = false;
        _passColors = null;

        On_TileDrawing.PreDrawTiles += OnPreDrawTiles;

        MethodInfo? drawMethod = typeof(TileDrawing).GetMethod("Draw", BindingFlags.Instance | BindingFlags.Public);
        if (drawMethod is not null)
        {
            try
            {
                _tileDrawCullHook = new ILHook(drawMethod, static il => _ilPatchApplied = PatchTileDrawSolidCull(il));
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"[Adamantine] Could not IL-patch TileDrawing.Draw solid cull: {ex.Message}");
                _ilPatchApplied = false;
            }
        }

        if (!_ilPatchApplied)
        {
            On_TileDrawing.DrawSingleTile += OnDrawSingleTile;
            _drawSingleTileHooked = true;
        }
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        BuildLookupTables();
        if (ModdedCullableTileTypes > 0)
        {
            Mod.Logger.Info(
                $"[Adamantine] Pitch-black solid cull: {ModdedCullableTileTypes} modded opaque terrain tiles enabled (glow/custom-draw tiles preserved).");
        }
        _zeroGlobalTileDrawHooks = CheckAllowedGlobalTileDrawHooks(
            out bool whitelistedCalamity,
            out bool whitelistedSpirit,
            out int spiritExcluded,
            out string rejectReason);
        if (whitelistedCalamity && TileDrawIlCullActive)
        {
            Mod.Logger.Info("[Adamantine] Whitelisted CalamityMod FancyTileMergeGlobalTile.PostDraw; zero-trampoline TileDrawing.Draw IL cull stays active.");
        }
        if (whitelistedSpirit && TileDrawIlCullActive)
        {
            Mod.Logger.Info($"[Adamantine] Whitelisted SpiritReforged GlobalTile draw hooks (excluded {spiritExcluded} special tile types); zero-trampoline TileDrawing.Draw IL cull stays active.");
        }
        if (!TileDrawIlCullActive && !string.IsNullOrEmpty(rejectReason))
        {
            Mod.Logger.Info($"[Adamantine] TileDrawing.Draw IL cull deferred to DrawSingleTile fallback ({rejectReason}).");
        }

        // Only attach the per-tile DrawSingleTile detour if the zero-trampoline ILHook cannot run.
        if (!TileDrawIlCullActive && !_drawSingleTileHooked)
        {
            On_TileDrawing.DrawSingleTile += OnDrawSingleTile;
            _drawSingleTileHooked = true;
        }
    }

    public override void OnWorldLoad()
    {
        if (Main.dedServ || !_zeroGlobalTileDrawHooks || _cullMask is null || _spiritAssembly is null)
            return;

        // Re-apply SpiritReforged exclusion sets on world load in case any registry was populated during PostSetupContent.
        if (!ApplySpiritExclusions(_spiritAssembly, _cullMask, out _))
        {
            _zeroGlobalTileDrawHooks = false;
            if (!_drawSingleTileHooked)
            {
                On_TileDrawing.DrawSingleTile += OnDrawSingleTile;
                _drawSingleTileHooked = true;
            }
        }
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_TileDrawing.PreDrawTiles -= OnPreDrawTiles;
            if (_drawSingleTileHooked)
            {
                On_TileDrawing.DrawSingleTile -= OnDrawSingleTile;
                _drawSingleTileHooked = false;
            }
            _tileDrawCullHook?.Dispose();
            _tileDrawCullHook = null;
        }

        _ilPatchApplied = false;
        _zeroGlobalTileDrawHooks = false;
        _cullMask = null;
        _opaqueNeighborType = null;
        _hasGlobalSpelunkHook = false;
        _hasGlobalDangerHook = false;
        _hasGlobalBiomeSightHook = false;
        _spiritAssembly = null;
        _spiritDrawOrderActive = false;
        _spiritWindActive = false;
        _spiritRoastActive = false;
        _spiritBotanistActive = false;
        _spiritChristmasActive = false;
        _spiritVanillaMergeActive = false;
        _fargoShadowChestActive = false;
        ModdedCullableTileTypes = 0;
        _passSolidActive = false;
        _canCullThisFrame = false;
        _passActiveBuffMask = 0;
        _frameGuardInitialized = false;
        _passColors = null;
    }

    internal static bool IsAllowedPreDrawHook(string? declaringTypeFullName, string? methodName) =>
        methodName == "PreDraw" &&
        declaringTypeFullName is
            "SpiritReforged.Common.TileCommon.DrawOrderGlobalTile" or
            "SpiritReforged.Common.TileCommon.WindTileRenderer" or
            "SpiritReforged.Content.Savanna.Items.RoastGlobalTile" or
            "SpiritReforged.Content.Forest.Botanist.Items.BotanistGlobalTile" or
            "FargowiltasSouls.Content.NPCs.EternityModeNPCs.VanillaEnemies.Hell.LockedShadowChestTile";

    internal static bool IsAllowedPostDrawHook(string? declaringTypeFullName, string? methodName) =>
        methodName == "PostDraw" &&
        declaringTypeFullName is
            "CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile" or
            "SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile" or
            "SpiritReforged.Content.Forest.Misc.ChristmasTreeTops.ChristmasTreeFunctionality" or
            "TileHelper.Common.GlowmaskTile";

    private static bool CheckAllowedGlobalTileDrawHooks(
        out bool whitelistedCalamity,
        out bool whitelistedSpirit,
        out int spiritExcluded,
        out string rejectReason)
    {
        whitelistedCalamity = false;
        whitelistedSpirit = false;
        spiritExcluded = 0;
        rejectReason = "";
        _spiritAssembly = null;
        _spiritDrawOrderActive = false;
        _spiritWindActive = false;
        _spiritRoastActive = false;
        _spiritBotanistActive = false;
        _spiritChristmasActive = false;
        _spiritVanillaMergeActive = false;
        _fargoShadowChestActive = false;
        try
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo? preField = typeof(TileLoader).GetField("HookPreDraw", flags);
            FieldInfo? postField = typeof(TileLoader).GetField("HookPostDraw", flags);
            if (preField?.GetValue(null) is not Array pre || postField?.GetValue(null) is not Array post)
            {
                rejectReason = "HookPreDraw/HookPostDraw missing";
                return false;
            }

            Assembly? spiritAsm = null;
            foreach (object? item in pre)
            {
                if (item is not Delegate d)
                {
                    rejectReason = "non-delegate PreDraw hook";
                    return false;
                }
                MethodInfo mi = d.Method;
                string? typeName = d.Target?.GetType().FullName ?? mi.DeclaringType?.FullName;
                if (!IsAllowedPreDrawHook(typeName, mi.Name))
                {
                    rejectReason = $"PreDraw={typeName}.{mi.Name}";
                    return false;
                }
                if (typeName == "FargowiltasSouls.Content.NPCs.EternityModeNPCs.VanillaEnemies.Hell.LockedShadowChestTile")
                {
                    _fargoShadowChestActive = true;
                }
                else
                {
                    whitelistedSpirit = true;
                    spiritAsm ??= d.Target?.GetType().Assembly ?? mi.DeclaringType?.Assembly;
                    switch (typeName)
                    {
                        case "SpiritReforged.Common.TileCommon.DrawOrderGlobalTile": _spiritDrawOrderActive = true; break;
                        case "SpiritReforged.Common.TileCommon.WindTileRenderer": _spiritWindActive = true; break;
                        case "SpiritReforged.Content.Savanna.Items.RoastGlobalTile": _spiritRoastActive = true; break;
                        case "SpiritReforged.Content.Forest.Botanist.Items.BotanistGlobalTile": _spiritBotanistActive = true; break;
                    }
                }
            }

            foreach (object? item in post)
            {
                if (item is not Delegate d)
                {
                    rejectReason = "non-delegate PostDraw hook";
                    return false;
                }
                MethodInfo mi = d.Method;
                string? typeName = d.Target?.GetType().FullName ?? mi.DeclaringType?.FullName;
                if (!IsAllowedPostDrawHook(typeName, mi.Name))
                {
                    rejectReason = $"PostDraw={typeName}.{mi.Name}";
                    return false;
                }
                if (typeName == "CalamityMod.Systems.TileBlendMergeSystem+FancyTileMergeGlobalTile")
                {
                    whitelistedCalamity = true;
                }
                else if (typeName == "TileHelper.Common.GlowmaskTile")
                {
                    // GlowmaskTile.PostDraw only runs for sloped/half-block tiles; ShouldSkipSolidTileInDraw already excludes both.
                    whitelistedSpirit = true;
                    spiritAsm ??= d.Target?.GetType().Assembly ?? mi.DeclaringType?.Assembly;
                }
                else
                {
                    whitelistedSpirit = true;
                    spiritAsm ??= d.Target?.GetType().Assembly ?? mi.DeclaringType?.Assembly;
                    if (typeName == "SpiritReforged.Common.TileCommon.TileMerging.VanillaMergeTile")
                        _spiritVanillaMergeActive = true;
                    else if (typeName == "SpiritReforged.Content.Forest.Misc.ChristmasTreeTops.ChristmasTreeFunctionality")
                        _spiritChristmasActive = true;
                }
            }

            if (_fargoShadowChestActive && _cullMask is not null && TileID.Containers < _cullMask.Length)
            {
                _cullMask[TileID.Containers] = 0;
            }
            if (whitelistedSpirit)
            {
                if (spiritAsm is null || _cullMask is null)
                {
                    rejectReason = "spiritAsm or cullable table null";
                    return false;
                }
                if (!ApplySpiritExclusions(spiritAsm, _cullMask, out spiritExcluded))
                {
                    rejectReason = "ApplySpiritExclusions failed";
                    return false;
                }
                _spiritAssembly = spiritAsm;
            }
            return true;
        }
        catch (Exception ex)
        {
            rejectReason = ex.Message;
            // Fail safe: fall back to DrawSingleTile detour.
        }
        return false;
    }

    private static bool ApplySpiritExclusions(Assembly spiritAsm, byte[] cullMask, out int excludedCount)
    {
        excludedCount = 0;
        const BindingFlags sflags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            if (_spiritDrawOrderActive)
            {
                Type? dos = spiritAsm.GetType("SpiritReforged.Common.TileCommon.DrawOrderSystem");
                if (dos?.GetField("DrawOrderTypes", sflags)?.GetValue(null) is not System.Collections.IDictionary dict)
                    return false;
                foreach (object? key in dict.Keys)
                {
                    if (key is int t && (uint)t < (uint)cullMask.Length && (cullMask[t] & CullBitAllowed) != 0)
                    {
                        cullMask[t] = 0;
                        excludedCount++;
                    }
                }
            }

            if (_spiritWindActive)
            {
                Type? wtr = spiritAsm.GetType("SpiritReforged.Common.TileCommon.WindTileRenderer");
                if (wtr?.GetField("TileDrawInWind", sflags)?.GetValue(null) is not System.Collections.IList list)
                    return false;
                int limit = Math.Min(list.Count, cullMask.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (list[t] is not null && (cullMask[t] & CullBitAllowed) != 0)
                    {
                        cullMask[t] = 0;
                        excludedCount++;
                    }
                }
            }

            if (_spiritRoastActive)
            {
                bool[] campfires = TileID.Sets.Campfire;
                int limit = Math.Min(campfires.Length, cullMask.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (campfires[t] && (cullMask[t] & CullBitAllowed) != 0)
                    {
                        cullMask[t] = 0;
                        excludedCount++;
                    }
                }
            }

            if (_spiritBotanistActive)
            {
                Type? hs = spiritAsm.GetType("SpiritReforged.Common.TileCommon.PresetTiles.HerbSet");
                if (hs?.GetField("IsHerb", sflags)?.GetValue(null) is not bool[] herbs)
                    return false;
                int limit = Math.Min(herbs.Length, cullMask.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (herbs[t] && (cullMask[t] & CullBitAllowed) != 0)
                    {
                        cullMask[t] = 0;
                        excludedCount++;
                    }
                }
            }

            if (_spiritChristmasActive && 171 < cullMask.Length && (cullMask[171] & CullBitAllowed) != 0)
            {
                cullMask[171] = 0;
                excludedCount++;
            }

            if (_spiritVanillaMergeActive && 40 < cullMask.Length && (cullMask[40] & CullBitAllowed) != 0)
            {
                cullMask[40] = 0;
                excludedCount++;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool PatchTileDrawSolidCull(ILContext il)
    {
        if (ShouldSkipMethod is null)
            return false;

        var c = new ILCursor(il);
        int xLoc = -1;
        int yLoc = -1;
        int tileLoc = -1;

        // Locate Tilemap.get_Item(x, y) -> stloc tileLoc and capture x/y local indices dynamically.
        if (!c.TryGotoNext(MoveType.Before,
                i => i.MatchLdloc(out xLoc),
                i => i.MatchLdloc(out yLoc),
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "get_Item" &&
                     mr.DeclaringType.FullName == "Terraria.Tilemap",
                i => i.MatchStloc(out tileLoc)))
        {
            return false;
        }

        // Advance to IsTileDrawLayerSolid(...) followed by ldarg.1 (solidLayer) and bne.un continueLabel.
        ILLabel? continueLabel = null;
        if (!c.TryGotoNext(MoveType.After,
                i => i.OpCode == OpCodes.Call &&
                     i.Operand is MethodReference mr &&
                     mr.Name == "IsTileDrawLayerSolid",
                i => i.MatchLdarg(1),
                i => i.MatchBneUn(out continueLabel)) ||
            continueLabel is null)
        {
            return false;
        }

        // Emit directly after bne.un (verified 0 incoming branches into this spot in tModLoader.dll).
        c.Emit(OpCodes.Ldarg_1);
        c.Emit(OpCodes.Ldloc, il.Body.Variables[xLoc]);
        c.Emit(OpCodes.Ldloc, il.Body.Variables[yLoc]);
        c.Emit(OpCodes.Ldloc, il.Body.Variables[tileLoc]);
        c.Emit(OpCodes.Call, ShouldSkipMethod);
        c.Emit(OpCodes.Brtrue, continueLabel);
        return true;
    }

    private static void OnPreDrawTiles(
        On_TileDrawing.orig_PreDrawTiles orig,
        TileDrawing self,
        bool solidLayer,
        bool forRenderTargets,
        bool intoRenderTargets)
    {
        bool canCull = ComputeCanCullThisFrame(out byte activeBuffMask);
        _canCullThisFrame = canCull;
        _passActiveBuffMask = activeBuffMask;
        _frameGuardInitialized = true;

        Vector3[] colors = null!;
        bool active = solidLayer &&
                      canCull &&
                      AdamantineConfig.FastBlackSolidCullEnabled &&
                      _cullMask is not null &&
                      _opaqueNeighborType is not null &&
                      LightMapAccess.TryGetActiveGridFast(
                          out _passAx, out _passAy, out _passAw, out _passAh, out _, out _,
                          out colors, out _passMapH);

        _passSolidActive = active;
        if (active)
        {
            _passColors = colors;
            _passGb = Lighting.GlobalBrightness;
            _passMaxX2 = Main.maxTilesX - 2;
            _passMaxY2 = Main.maxTilesY - 2;
            int ws = (int)Main.worldSurface;
            _passSurfaceSeamMin = ws;
            _passSurfaceSeamMax = ws + 3;
        }
        else
        {
            _passColors = null;
        }

        orig(self, solidLayer, forRenderTargets, intoRenderTargets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ComputeCanCullThisFrame(out byte activeBuffMask)
    {
        activeBuffMask = 0;
        if (Main.shimmerAlpha > 0f)
            return false;

        LightMode mode = Lighting.Mode;
        if (mode != LightMode.Color && mode != LightMode.White)
            return false;

        // IL-verified against Terraria.GameContent.Drawing.TileDrawing.DrawSingleTile:
        // - nightVision is baked into LightMap._colors (pitch-black stays pitch-black).
        // - detectCreature (Hunter) only highlights NPCs, never tiles.
        // - findTreasure / dangerSense / biomeSight only highlight specific tile types (tracked
        //   per-type in _cullMask); fall back safely only if a GlobalTile hooks that predicate.
        Player? player = Main.LocalPlayer;
        if (player is not null)
        {
            if (player.findTreasure)
            {
                if (_hasGlobalSpelunkHook)
                    return false;
                activeBuffMask |= CullBitSpelunker;
            }
            if (player.dangerSense)
            {
                if (_hasGlobalDangerHook)
                    return false;
                activeBuffMask |= CullBitDanger;
            }
            if (player.biomeSight)
            {
                if (_hasGlobalBiomeSightHook)
                    return false;
                activeBuffMask |= CullBitBiomeSight;
            }
        }

        return true;
    }

    internal static void ResetStats()
    {
        CulledTiles = 0;
        DrawnTiles = 0;
    }

    internal static bool IsSafeModTileTypeForBlackCull(Type modTileType)
    {
        if (modTileType.GetInterfaces().Length != ModTileBaseInterfaceCount)
            return false;

        foreach (MethodInfo mi in modTileType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            Type? decl = mi.DeclaringType;
            if (decl == typeof(ModTile) || decl == typeof(ModBlockType) || decl == typeof(object))
                continue;

            string name = mi.Name;
            if (name is "PreDraw" or "PostDraw" or "SpecialDraw" or "DrawEffects" or "EmitParticles" or "ModifyLight" ||
                name.Contains("Glow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (PropertyInfo pi in modTileType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            Type? decl = pi.DeclaringType;
            if (decl == typeof(ModTile) || decl == typeof(ModBlockType))
                continue;

            if (pi.Name.Contains("Glow", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool IsVanillaDangerousTileType(int t)
    {
        if ((uint)t < (uint)TileID.Sets.Boulders.Length && TileID.Sets.Boulders[t])
            return true;

        // Exact tile ID set verified from Terraria.GameContent.Drawing.TileDrawing::IsTileDangerous IL.
        return t is
            32 or 37 or 48 or 51 or 58 or 69 or 76 or 80 or 85 or
            135 or 137 or 141 or 162 or 210 or 229 or 230 or 232 or
            314 or 352 or 411 or 442 or 443 or 444 or 481 or 482 or 483 or 485 or 654;
    }

    private static bool HasNonEmptyTileLoaderHook(string fieldName)
    {
        try
        {
            FieldInfo? fi = typeof(TileLoader).GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (fi?.GetValue(null) is not Array arr)
                return true; // Fail closed if tModLoader internals changed
            return arr.Length > 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool ModTileOverrides(Type modTileType, string methodName)
    {
        foreach (MethodInfo mi in modTileType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (mi.Name != methodName)
                continue;
            Type? decl = mi.DeclaringType;
            if (decl != typeof(ModTile) && decl != typeof(ModBlockType) && decl != typeof(object))
                return true;
        }
        return false;
    }

    private static void BuildLookupTables()
    {
        int totalTiles = Math.Max(Main.tileSolid.Length, TileLoader.TileCount);
        var cullMask = new byte[totalTiles];
        var opaqueNeighbor = new bool[totalTiles];
        int moddedCount = 0;

        _hasGlobalSpelunkHook = HasNonEmptyTileLoaderHook("HookIsTileSpelunkable");
        _hasGlobalDangerHook = HasNonEmptyTileLoaderHook("HookIsTileDangerous");
        _hasGlobalBiomeSightHook = HasNonEmptyTileLoaderHook("HookIsTileBiomeSightable");

        for (int t = 0; t < totalTiles; t++)
        {
            bool solid = t < Main.tileSolid.Length && Main.tileSolid[t];
            bool solidTop = t < Main.tileSolidTop.Length && Main.tileSolidTop[t];
            bool blockLight = t < Main.tileBlockLight.Length && Main.tileBlockLight[t];
            bool drawsWalls = t < TileID.Sets.DrawsWalls.Length && TileID.Sets.DrawsWalls[t];
            bool cracked = t < TileID.Sets.CrackedBricks.Length && TileID.Sets.CrackedBricks[t];
            bool isOpaqueFull = solid && !solidTop && blockLight && !drawsWalls && !cracked;
            opaqueNeighbor[t] = isOpaqueFull;

            if (!isOpaqueFull)
                continue;

            bool frameImportant = t < Main.tileFrameImportant.Length && Main.tileFrameImportant[t];
            bool lighted = t < Main.tileLighted.Length && Main.tileLighted[t];
            bool hasGlow = t < Main.tileGlowMask.Length && Main.tileGlowMask[t] != -1;
            bool shines = t < Main.tileShine.Length && Main.tileShine[t] > 0;
            bool hasOutlines = t < TileID.Sets.HasOutlines.Length && TileID.Sets.HasOutlines[t];

            if (frameImportant || lighted || hasGlow || shines || hasOutlines)
                continue;

            byte mask = 0;
            ModTile? mt = null;
            if (t < TileID.Count)
            {
                mask = CullBitAllowed;
            }
            else
            {
                try
                {
                    bool solidLayerOk = t >= TileID.Sets.DrawTileInSolidLayer.Length ||
                                        (TileID.Sets.DrawTileInSolidLayer[t] ?? true);
                    mt = TileLoader.GetTile(t);
                    if (solidLayerOk && mt is not null && IsSafeModTileTypeForBlackCull(mt.GetType()))
                    {
                        mask = CullBitAllowed;
                        moddedCount++;
                    }
                }
                catch
                {
                    mask = 0;
                }
            }

            if (mask == 0)
                continue;

            // Mark per-buff highlight bits so Spelunker / Dangersense / BiomeSight still highlight
            // matching blocks while allowing ~97% of plain pitch-black terrain blocks to cull.
            if ((t < Main.tileSpelunker.Length && Main.tileSpelunker[t]) ||
                t == 185 || t == 186 ||
                (mt is not null && ModTileOverrides(mt.GetType(), "IsTileSpelunkable")))
            {
                mask |= CullBitSpelunker;
            }

            if (IsVanillaDangerousTileType(t) ||
                (mt is not null && ModTileOverrides(mt.GetType(), "IsTileDangerous")))
            {
                mask |= CullBitDanger;
            }

            if ((t < TileID.Sets.CorruptBiomeSight.Length && TileID.Sets.CorruptBiomeSight[t]) ||
                (t < TileID.Sets.CrimsonBiomeSight.Length && TileID.Sets.CrimsonBiomeSight[t]) ||
                (t < TileID.Sets.HallowBiomeSight.Length && TileID.Sets.HallowBiomeSight[t]) ||
                t == 474 || t == 195 ||
                (mt is not null && ModTileOverrides(mt.GetType(), "IsTileBiomeSightable")))
            {
                mask |= CullBitBiomeSight;
            }

            cullMask[t] = mask;
        }

        ModdedCullableTileTypes = moddedCount;
        _cullMask = cullMask;
        _opaqueNeighborType = opaqueNeighbor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsInSurfaceSeam(int y, int seamMin, int seamMax) =>
        y >= seamMin && y <= seamMax;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipSolidTileInDraw(bool solidLayer, int x, int y, Tile tile)
    {
        if (!solidLayer || !_passSolidActive || !_zeroGlobalTileDrawHooks)
            return false;

        Vector3[]? colors = _passColors;
        if (colors is null)
            return false;

        // LightMap-FIRST check: rejects lit tiles in ~3 cycles with zero TileData reads.
        int lx = x - _passAx;
        int ly = y - _passAy;
        if ((uint)lx >= (uint)_passAw || (uint)ly >= (uint)_passAh)
            return false;

        ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
        if (!LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, _passMapH, _passGb))
            return false;

        if ((uint)(x - 1) >= (uint)_passMaxX2 || (uint)(y - 1) >= (uint)_passMaxY2)
            return false;

        if (IsInSurfaceSeam(y, _passSurfaceSeamMin, _passSurfaceSeamMax))
            return false;

        byte[]? cullMask = _cullMask;
        bool[]? opaque = _opaqueNeighborType;
        if (cullMask is null || opaque is null)
            return false;

        int type = tile.TileType;
        if ((uint)type >= (uint)cullMask.Length)
            return false;

        byte flags = cullMask[type];
        if ((flags & CullBitAllowed) == 0 || (flags & _passActiveBuffMask) != 0)
            return false;

        if (tile.IsActuated ||
            tile.IsTileInvisible ||
            tile.IsTileFullbright ||
            tile.IsHalfBlock ||
            tile.Slope != SlopeType.Solid ||
            tile.LiquidAmount != 0)
            return false;

        if (!IsOpaqueFullBlock(Main.tile[x - 1, y], opaque) ||
            !IsOpaqueFullBlock(Main.tile[x + 1, y], opaque) ||
            !IsOpaqueFullBlock(Main.tile[x, y - 1], opaque) ||
            !IsOpaqueFullBlock(Main.tile[x, y + 1], opaque))
            return false;

        CulledTiles++;
        return true;
    }

    private static void OnDrawSingleTile(
        On_TileDrawing.orig_DrawSingleTile orig,
        TileDrawing self,
        TileDrawInfo drawData,
        bool solidLayer,
        int waterStyleOverride,
        Vector2 screenPosition,
        Vector2 screenOffset,
        int tileX,
        int tileY)
    {
        if (solidLayer &&
            AdamantineConfig.FastBlackSolidCullEnabled &&
            _canCullThisFrame &&
            ShouldCullOccludedBlackTile(tileX, tileY))
        {
            CulledTiles++;
            return;
        }

        if (!_frameGuardInitialized && solidLayer)
        {
            _canCullThisFrame = ComputeCanCullThisFrame(out _passActiveBuffMask);
            _frameGuardInitialized = true;
        }

        DrawnTiles++;
        orig(self, drawData, solidLayer, waterStyleOverride, screenPosition, screenOffset, tileX, tileY);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldCullOccludedBlackTile(int x, int y)
    {
        Vector3[]? colors = _passColors;
        if (_passSolidActive && colors is not null)
        {
            int lx = x - _passAx;
            int ly = y - _passAy;
            if ((uint)lx >= (uint)_passAw || (uint)ly >= (uint)_passAh)
                return false;

            ref Vector3 cBase = ref MemoryMarshal.GetArrayDataReference(colors);
            if (!LightMapAccess.IsTilePitchBlack(ref cBase, lx, ly, _passMapH, _passGb))
                return false;
        }
        else
        {
            Color c = Lighting.GetColor(x, y);
            if ((c.PackedValue & 0x00FFFFFFu) != 0u)
                return false;
        }

        byte[]? cullMask = _cullMask;
        bool[]? opaque = _opaqueNeighborType;
        if (cullMask is null || opaque is null)
            return false;

        if ((uint)(x - 1) >= (uint)(Main.maxTilesX - 2) ||
            (uint)(y - 1) >= (uint)(Main.maxTilesY - 2))
            return false;

        int seamMin = (int)Main.worldSurface;
        if (IsInSurfaceSeam(y, seamMin, seamMin + 3))
            return false;

        Tile tile = Main.tile[x, y];
        if (!tile.HasTile)
            return false;

        int type = tile.TileType;
        if ((uint)type >= (uint)cullMask.Length)
            return false;

        byte flags = cullMask[type];
        if ((flags & CullBitAllowed) == 0 || (flags & _passActiveBuffMask) != 0)
            return false;

        if (tile.IsActuated ||
            tile.IsTileInvisible ||
            tile.IsTileFullbright ||
            tile.IsHalfBlock ||
            tile.Slope != SlopeType.Solid ||
            tile.LiquidAmount != 0)
            return false;

        return IsOpaqueFullBlock(Main.tile[x - 1, y], opaque) &&
               IsOpaqueFullBlock(Main.tile[x + 1, y], opaque) &&
               IsOpaqueFullBlock(Main.tile[x, y - 1], opaque) &&
               IsOpaqueFullBlock(Main.tile[x, y + 1], opaque);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOpaqueFullBlock(Tile t, bool[] opaque)
    {
        if (!t.HasTile || t.IsActuated || t.IsTileInvisible || t.IsHalfBlock || t.Slope != SlopeType.Solid)
            return false;
        int tt = t.TileType;
        return (uint)tt < (uint)opaque.Length && opaque[tt];
    }

    internal static bool EvaluateCullMaskDecisionTest(byte tileMask, byte activeBuffMask) =>
        (tileMask & CullBitAllowed) != 0 && (tileMask & activeBuffMask) == 0;

    /// <summary>
    /// Pure helper exposed for deterministic parity testing in HeadlessTestSuite.
    /// </summary>
    internal static bool EvaluateCullDecisionTest(
        bool isVanillaCullable,
        bool isFullOpaque,
        bool isFullbright,
        bool hasHighlightBuff,
        bool leftOpaque,
        bool rightOpaque,
        bool upOpaque,
        bool downOpaque,
        Color tileLight)
    {
        if (!isVanillaCullable || !isFullOpaque || isFullbright || hasHighlightBuff)
            return false;
        if (!leftOpaque || !rightOpaque || !upOpaque || !downOpaque)
            return false;
        return (tileLight.PackedValue & 0x00FFFFFFu) == 0u && PitchBlackPacked == 0xFF000000u;
    }
}

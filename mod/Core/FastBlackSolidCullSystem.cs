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

    private static readonly MethodInfo? ShouldSkipMethod =
        typeof(FastBlackSolidCullSystem).GetMethod(nameof(ShouldSkipSolidTileInDraw), BindingFlags.Static | BindingFlags.Public);

    private static ILHook? _tileDrawCullHook;
    private static bool _drawSingleTileHooked;
    private static bool _zeroGlobalTileDrawHooks;
    private static bool _ilPatchApplied;

    private static bool[]? _cullableType;
    private static bool[]? _opaqueNeighborType;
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
        _cullableType = null;
        _opaqueNeighborType = null;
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
        if (Main.dedServ || !_zeroGlobalTileDrawHooks || _cullableType is null || _spiritAssembly is null)
            return;

        // Re-apply SpiritReforged exclusion sets on world load in case any registry was populated during PostSetupContent.
        if (!ApplySpiritExclusions(_spiritAssembly, _cullableType, out _))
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
        _cullableType = null;
        _opaqueNeighborType = null;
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

            if (_fargoShadowChestActive && _cullableType is not null && TileID.Containers < _cullableType.Length)
            {
                _cullableType[TileID.Containers] = false;
            }
            if (whitelistedSpirit)
            {
                if (spiritAsm is null || _cullableType is null)
                {
                    rejectReason = "spiritAsm or cullable table null";
                    return false;
                }
                if (!ApplySpiritExclusions(spiritAsm, _cullableType, out spiritExcluded))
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

    private static bool ApplySpiritExclusions(Assembly spiritAsm, bool[] cullable, out int excludedCount)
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
                    if (key is int t && (uint)t < (uint)cullable.Length && cullable[t])
                    {
                        cullable[t] = false;
                        excludedCount++;
                    }
                }
            }

            if (_spiritWindActive)
            {
                Type? wtr = spiritAsm.GetType("SpiritReforged.Common.TileCommon.WindTileRenderer");
                if (wtr?.GetField("TileDrawInWind", sflags)?.GetValue(null) is not System.Collections.IList list)
                    return false;
                int limit = Math.Min(list.Count, cullable.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (list[t] is not null && cullable[t])
                    {
                        cullable[t] = false;
                        excludedCount++;
                    }
                }
            }

            if (_spiritRoastActive)
            {
                bool[] campfires = TileID.Sets.Campfire;
                int limit = Math.Min(campfires.Length, cullable.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (campfires[t] && cullable[t])
                    {
                        cullable[t] = false;
                        excludedCount++;
                    }
                }
            }

            if (_spiritBotanistActive)
            {
                Type? hs = spiritAsm.GetType("SpiritReforged.Common.TileCommon.PresetTiles.HerbSet");
                if (hs?.GetField("IsHerb", sflags)?.GetValue(null) is not bool[] herbs)
                    return false;
                int limit = Math.Min(herbs.Length, cullable.Length);
                for (int t = 0; t < limit; t++)
                {
                    if (herbs[t] && cullable[t])
                    {
                        cullable[t] = false;
                        excludedCount++;
                    }
                }
            }

            if (_spiritChristmasActive && 171 < cullable.Length && cullable[171])
            {
                cullable[171] = false;
                excludedCount++;
            }

            if (_spiritVanillaMergeActive && 40 < cullable.Length && cullable[40])
            {
                cullable[40] = false;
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
        bool canCull = ComputeCanCullThisFrame();
        _canCullThisFrame = canCull;
        _frameGuardInitialized = true;

        Vector3[] colors = null!;
        bool active = solidLayer &&
                      canCull &&
                      AdamantineConfig.FastBlackSolidCullEnabled &&
                      _cullableType is not null &&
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
    private static bool ComputeCanCullThisFrame()
    {
        if (Main.shimmerAlpha > 0f)
            return false;

        LightMode mode = Lighting.Mode;
        if (mode != LightMode.Color && mode != LightMode.White)
            return false;

        Player? player = Main.LocalPlayer;
        if (player is not null &&
            (player.dangerSense || player.findTreasure || player.biomeSight || player.detectCreature || player.nightVision))
            return false;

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

    private static void BuildLookupTables()
    {
        int totalTiles = Math.Max(Main.tileSolid.Length, TileLoader.TileCount);
        var cullable = new bool[totalTiles];
        var opaqueNeighbor = new bool[totalTiles];
        int moddedCount = 0;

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

            if (t < TileID.Count)
            {
                cullable[t] = true;
            }
            else
            {
                try
                {
                    bool solidLayerOk = t >= TileID.Sets.DrawTileInSolidLayer.Length ||
                                        (TileID.Sets.DrawTileInSolidLayer[t] ?? true);
                    ModTile? mt = TileLoader.GetTile(t);
                    if (solidLayerOk && mt is not null && IsSafeModTileTypeForBlackCull(mt.GetType()))
                    {
                        cullable[t] = true;
                        moddedCount++;
                    }
                }
                catch
                {
                    cullable[t] = false;
                }
            }
        }

        ModdedCullableTileTypes = moddedCount;
        _cullableType = cullable;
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

        bool[]? cullable = _cullableType;
        bool[]? opaque = _opaqueNeighborType;
        if (cullable is null || opaque is null)
            return false;

        int type = tile.TileType;
        if ((uint)type >= (uint)cullable.Length || !cullable[type])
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
            _canCullThisFrame = ComputeCanCullThisFrame();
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

        bool[]? cullable = _cullableType;
        bool[]? opaque = _opaqueNeighborType;
        if (cullable is null || opaque is null)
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
        if ((uint)type >= (uint)cullable.Length || !cullable[type])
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

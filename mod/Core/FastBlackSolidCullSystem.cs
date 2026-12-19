#nullable enable
using System;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Culls strictly vanilla, pitch-black (RGB=0), 4-side-occluded solid tiles in
/// TileDrawing.DrawSingleTile (solidLayer == true).
///
/// Vanilla DrawSingleTile never checks tileLight == (0,0,0) before running GetTileDrawData
/// (13.3 KB), GetTileDrawTexture, outline/glow checks, and SpriteBatch/TileBatch submission.
/// On underground/desert/dungeon screens (~70-85% pitch-black), this skips thousands of
/// completely invisible dirt/stone/brick tiles while guaranteeing zero transparent edge silhouettes
/// and zero interference with modded tiles, glowmasks, fullbright coating, or player highlights.
/// </summary>
public sealed class FastBlackSolidCullSystem : ModSystem
{
    private const uint PitchBlackPacked = 0xFF000000u;

    private static bool[]? _cullableType;
    private static bool[]? _opaqueNeighborType;
    private static int _vanillaTileCount;
    private static bool _frameGuardInitialized;
    private static bool _canCullThisFrame;

    internal static long CulledTiles { get; private set; }
    internal static long DrawnTiles { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        _cullableType = null;
        _opaqueNeighborType = null;
        _vanillaTileCount = TileID.Count;
        _frameGuardInitialized = false;
        _canCullThisFrame = false;
        On_TileDrawing.PreDrawTiles += OnPreDrawTiles;
        On_TileDrawing.DrawSingleTile += OnDrawSingleTile;
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        BuildLookupTables();
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_TileDrawing.PreDrawTiles -= OnPreDrawTiles;
            On_TileDrawing.DrawSingleTile -= OnDrawSingleTile;
        }
        _cullableType = null;
        _opaqueNeighborType = null;
        _frameGuardInitialized = false;
        _canCullThisFrame = false;
    }

    private static void OnPreDrawTiles(
        On_TileDrawing.orig_PreDrawTiles orig,
        TileDrawing self,
        bool solidLayer,
        bool forRenderTargets,
        bool intoRenderTargets)
    {
        _canCullThisFrame = ComputeCanCullThisFrame();
        _frameGuardInitialized = true;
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

    private static void BuildLookupTables()
    {
        int totalTiles = Math.Max(Main.tileSolid.Length, TileLoader.TileCount);
        int vanillaCount = Math.Min(TileID.Count, totalTiles);
        var cullable = new bool[vanillaCount];
        var opaqueNeighbor = new bool[totalTiles];

        for (int t = 0; t < totalTiles; t++)
        {
            bool solid = t < Main.tileSolid.Length && Main.tileSolid[t];
            bool solidTop = t < Main.tileSolidTop.Length && Main.tileSolidTop[t];
            bool blockLight = t < Main.tileBlockLight.Length && Main.tileBlockLight[t];
            bool drawsWalls = t < TileID.Sets.DrawsWalls.Length && TileID.Sets.DrawsWalls[t];
            bool cracked = t < TileID.Sets.CrackedBricks.Length && TileID.Sets.CrackedBricks[t];
            bool isOpaqueFull = solid && !solidTop && blockLight && !drawsWalls && !cracked;
            opaqueNeighbor[t] = isOpaqueFull;

            if (t >= vanillaCount || !isOpaqueFull)
                continue;

            bool frameImportant = t < Main.tileFrameImportant.Length && Main.tileFrameImportant[t];
            bool lighted = t < Main.tileLighted.Length && Main.tileLighted[t];
            bool hasGlow = t < Main.tileGlowMask.Length && Main.tileGlowMask[t] != -1;
            bool shines = t < Main.tileShine.Length && Main.tileShine[t] > 0;
            bool hasOutlines = t < TileID.Sets.HasOutlines.Length && TileID.Sets.HasOutlines[t];

            cullable[t] = !frameImportant && !lighted && !hasGlow && !shines && !hasOutlines;
        }

        _vanillaTileCount = vanillaCount;
        _cullableType = cullable;
        _opaqueNeighborType = opaqueNeighbor;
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
        var cfg = AdamantineConfig.Instance;
        if (solidLayer &&
            _canCullThisFrame &&
            (cfg is null || cfg.EnableFastBlackSolidCull) &&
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
        bool[]? cullable = _cullableType;
        bool[]? opaque = _opaqueNeighborType;
        if (cullable is null || opaque is null)
            return false;

        if ((uint)(x - 1) >= (uint)(Main.maxTilesX - 2) ||
            (uint)(y - 1) >= (uint)(Main.maxTilesY - 2))
            return false;

        Tile tile = Main.tile[x, y];
        if (!tile.HasTile)
            return false;

        int type = tile.TileType;
        if ((uint)type >= (uint)_vanillaTileCount || !cullable[type])
            return false;

        if (tile.IsActuated ||
            tile.IsTileInvisible ||
            tile.IsTileFullbright ||
            tile.IsHalfBlock ||
            tile.Slope != SlopeType.Solid ||
            tile.LiquidAmount != 0)
            return false;

        // Check tile light before reading 4 cardinal neighbors: in lit biomes (e.g. Glowing Mushroom),
        // most Mud/Stone blocks are non-black and exit immediately without 4 extra Tilemap lookups.
        Color c = Lighting.GetColor(x, y);
        if ((c.PackedValue & 0x00FFFFFFu) != 0u)
            return false;

        // Require all 4 cardinal neighbors to be opaque full blocks so no edge silhouette
        // against sky or lit walls can ever turn transparent.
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

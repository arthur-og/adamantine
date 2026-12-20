#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes Terraria.Main.ShouldDrawBackgroundTileAt(i, j) (called inside Main.DrawBackground):
/// - Eliminates the 3 redundant Tile == null checks per call (tModLoader 1.4.4 Tilemap uses flat
///   value-type arrays and is never null inside world bounds).
/// - Skips underground background tiles completely occluded behind full opaque solid blocks
///   (and their horizontal neighbors when caveParallax != 0), letting DrawBackground bypass
///   GetColor9Slice/4Slice and SpriteBatch.Draw with zero visual change.
/// </summary>
public sealed class FastBackgroundCullSystem : ModSystem
{
    private static bool[]? _opaqueTile;
    private static ILHook? _drawBgIlHook;
    private static Color[]? _bgSliceBuffer = new Color[9];
    private static Stopwatch? _bgStopwatch = new Stopwatch();

    internal static long BgChecked { get; private set; }
    internal static long BgCulled { get; private set; }
    internal static bool DrawBgZeroAllocActive { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        ResetStats();
        _opaqueTile = null;
        _bgSliceBuffer ??= new Color[9];
        _bgStopwatch ??= new Stopwatch();
        DrawBgZeroAllocActive = false;
        On_Main.ShouldDrawBackgroundTileAt += OnShouldDrawBackgroundTileAt;

        MethodInfo? drawBg = typeof(Main).GetMethod(
            "DrawBackground",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (drawBg is not null)
        {
            try
            {
                _drawBgIlHook = new ILHook(drawBg, static il => _ = PatchDrawBackgroundAllocations(il));
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"[Adamantine] Could not patch Main.DrawBackground allocations: {ex.Message}");
            }
        }
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ)
            return;

        int total = Math.Max(Main.tileSolid.Length, TileLoader.TileCount);
        var opaque = new bool[total];
        for (int t = 0; t < total; t++)
        {
            bool solid = t < Main.tileSolid.Length && Main.tileSolid[t];
            bool solidTop = t < Main.tileSolidTop.Length && Main.tileSolidTop[t];
            bool blockLight = t < Main.tileBlockLight.Length && Main.tileBlockLight[t];
            bool drawsWalls = t < TileID.Sets.DrawsWalls.Length && TileID.Sets.DrawsWalls[t];
            bool cracked = t < TileID.Sets.CrackedBricks.Length && TileID.Sets.CrackedBricks[t];
            opaque[t] = solid && !solidTop && blockLight && !drawsWalls && !cracked;
        }
        _opaqueTile = opaque;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_Main.ShouldDrawBackgroundTileAt -= OnShouldDrawBackgroundTileAt;
            _drawBgIlHook?.Dispose();
            _drawBgIlHook = null;
        }
        _opaqueTile = null;
        _bgSliceBuffer = null;
        _bgStopwatch = null;
        DrawBgZeroAllocActive = false;
    }

    private static readonly MethodInfo? GetBgSliceBufferMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(GetBgSliceBuffer), BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo? RestartBgStopwatchMethod =
        typeof(FastBackgroundCullSystem).GetMethod(nameof(RestartBgStopwatch), BindingFlags.Static | BindingFlags.Public);

    public static Color[] GetBgSliceBuffer() => _bgSliceBuffer ??= new Color[9];

    public static Stopwatch RestartBgStopwatch()
    {
        LightMapAccess.InvalidateGridCache();
        Stopwatch sw = _bgStopwatch ??= new Stopwatch();
        sw.Restart();
        return sw;
    }

    internal static bool PatchDrawBackgroundAllocations(ILContext il)
    {
        var c = new ILCursor(il);
        bool patchedSlice = false;
        bool patchedSw = false;

        // Replace per-frame `new Color[9]` in place (preserves every branch label and avoids EmitDelegate trampoline).
        if (GetBgSliceBufferMethod is not null &&
            c.TryGotoNext(MoveType.Before,
                i => i.MatchLdcI4(9),
                i => i.MatchNewarr<Color>()))
        {
            Instruction ldcInstr = c.Next!;
            Instruction newarrInstr = ldcInstr.Next!;
            ldcInstr.OpCode = OpCodes.Call;
            ldcInstr.Operand = GetBgSliceBufferMethod;
            newarrInstr.OpCode = OpCodes.Nop;
            newarrInstr.Operand = null;
            patchedSlice = true;
        }

        // Replace per-frame `new Stopwatch(); stloc swLoc; ldloc swLoc; sw.Start();`
        // with `call RestartBgStopwatch(); stloc swLoc;` (exact 1-instruction replacement, zero alloc).
        c.Index = 0;
        int swLoc = -1;
        if (RestartBgStopwatchMethod is not null &&
            c.TryGotoNext(MoveType.Before,
                i => i.MatchNewobj<Stopwatch>(),
                i => i.MatchStloc(out swLoc),
                i => i.MatchLdloc(out int ld) && ld == swLoc,
                i => i.MatchCallvirt<Stopwatch>(nameof(Stopwatch.Start))))
        {
            Instruction newobjInstr = c.Next!;
            Instruction stlocInstr = newobjInstr.Next!;
            Instruction ldlocInstr = stlocInstr.Next!;
            Instruction startInstr = ldlocInstr.Next!;

            // Mutate in place to preserve every branch label and instruction link cleanly.
            newobjInstr.OpCode = OpCodes.Call;
            newobjInstr.Operand = RestartBgStopwatchMethod;
            ldlocInstr.OpCode = OpCodes.Nop;
            ldlocInstr.Operand = null;
            startInstr.OpCode = OpCodes.Nop;
            startInstr.Operand = null;
            patchedSw = true;
        }

        DrawBgZeroAllocActive = patchedSlice || patchedSw;
        return patchedSlice && patchedSw;
    }

    internal static void ResetStats()
    {
        BgChecked = 0;
        BgCulled = 0;
    }

    private static bool OnShouldDrawBackgroundTileAt(On_Main.orig_ShouldDrawBackgroundTileAt orig, int i, int j)
    {
        var cfg = AdamantineConfig.Instance;
        bool[]? opaque = _opaqueTile;
        if ((cfg is not null && !cfg.EnableFastBackgroundCull) ||
            opaque is null ||
            (uint)(i - 1) >= (uint)(Main.maxTilesX - 2) ||
            (uint)(j - 1) >= (uint)(Main.maxTilesY - 2))
        {
            return orig(i, j);
        }

        BgChecked++;
        bool checkSides = Main.caveParallax != 0f;
        Tile center = Main.tile[i, j];

        if (checkSides)
        {
            Tile left = Main.tile[i - 1, j];
            Tile right = Main.tile[i + 1, j];
            if (IsOpaqueFullBlock(center, opaque) &&
                IsOpaqueFullBlock(left, opaque) &&
                IsOpaqueFullBlock(right, opaque))
            {
                BgCulled++;
                return false;
            }

            // Inline Main.WallLightAt(3) once (cuts Tilemap lookups 6->3 and ShouldShowInvisibleWalls 3->1).
            bool showInvis = Main.ShouldShowInvisibleWalls();
            bool[] wallLight = Main.wallLight;
            if (IsWallLight(center, wallLight, showInvis) ||
                IsWallLight(left, wallLight, showInvis) ||
                IsWallLight(right, wallLight, showInvis))
            {
                return true;
            }
        }
        else
        {
            if (IsOpaqueFullBlock(center, opaque))
            {
                BgCulled++;
                return false;
            }

            bool showInvis = Main.ShouldShowInvisibleWalls();
            if (IsWallLight(center, Main.wallLight, showInvis))
                return true;
        }

        BgCulled++;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWallLight(Tile t, bool[] wallLight, bool showInvis)
    {
        int wt = t.WallType;
        if ((uint)wt < (uint)wallLight.Length && wallLight[wt])
            return true;
        return !showInvis && t.IsWallInvisible;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOpaqueFullBlock(Tile t, bool[] opaque)
    {
        if (!t.HasTile || t.IsActuated || t.IsTileInvisible || t.IsHalfBlock || t.Slope != SlopeType.Solid)
            return false;
        int tt = t.TileType;
        return (uint)tt < (uint)opaque.Length && opaque[tt];
    }

    internal static bool ShouldDrawTest(
        bool centerOpaque,
        bool leftOpaque,
        bool rightOpaque,
        bool parallaxEnabled,
        bool wallLightCenter,
        bool wallLightLeft,
        bool wallLightRight)
    {
        if (centerOpaque && (!parallaxEnabled || (leftOpaque && rightOpaque)))
            return false;
        if (wallLightCenter)
            return true;
        return parallaxEnabled && (wallLightLeft || wallLightRight);
    }
}

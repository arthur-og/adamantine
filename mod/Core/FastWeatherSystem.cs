#nullable enable
using System;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Optimizes weather rendering and physics during Rain, Storms, and Blizzards (zero conflicting mod hooks):
/// - Hoists TextureAssets.Rain.Value, shimmer multiplier, and WaterStylesLoader outside the 600-drop loop.
/// - Culls far off-screen raindrops (generous 360 px top margin so incoming drops never pop) before
///   calling Collision.SolidCollision, Collision.WetCollision, and splash Dust.NewDust.
/// - Skips Lighting.GetColor and SpriteBatch.Draw for off-screen or pitch-black (RGB=0) raindrops while
///   preserving 100% vanilla visuals and ModWaterStyle.GetRainTexture() support for visible drops.
/// </summary>
public sealed class FastWeatherSystem : ModSystem
{
    private const float DrawMarginPx = 64f;
    private const float CullMarginSidePx = 160f;
    private const float CullMarginTopPx = 360f;
    private const float CullMarginBottomPx = 120f;

    private static int _lastActiveRain;
    private static int _clearProbeTick;

    internal static long RainDrawn { get; private set; }
    internal static long RainCulled { get; private set; }
    internal static long RainSkippedDraw { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        AdamantineConfig.RefreshCachedFlags();
        ResetStats();
        On_Main.DrawRain += OnDrawRain;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_Main.DrawRain -= OnDrawRain;
        }
    }

    internal static void ResetStats()
    {
        RainDrawn = 0;
        RainCulled = 0;
        RainSkippedDraw = 0;
        _lastActiveRain = 0;
        _clearProbeTick = 0;
    }

    private static void OnDrawRain(On_Main.orig_DrawRain orig, Main self)
    {
        if (!AdamantineConfig.FastWeatherEnabled || Main.spriteBatch is null || Main.rain is null)
        {
            orig(self);
            return;
        }

        // Delegate to vanilla when zoomed out so expanded viewport edges are never clipped.
        Vector2 zoom = Main.GameViewMatrix.Zoom;
        if (zoom.X < 1f || zoom.Y < 1f)
        {
            orig(self);
            return;
        }

        // Skip 600-slot rain array scan on 15/16 frames during clear weather (periodic probe catches modded rain).
        if (!Main.raining && _lastActiveRain == 0 && (++_clearProbeTick & 15) != 0)
        {
            TimeLogger.DetailedDrawTime(23);
            return;
        }

        bool shouldUpdate = !Main.gamePaused && (self.IsActive || Main.netMode == NetmodeID.MultiplayerClient);
        bool suppressRainDrawForBoss =
            (AdamantineConfig.BossAutoBoostEnabled && FastDustSystem.IsBossActive) ||
            FrameBudgetGovernorSystem.SuppressRainDraw;
        bool gameMenu = Main.gameMenu;
        Texture2D? vanillaRainTex = TextureAssets.Rain?.Value;
        WaterStylesLoader? waterStyles = null;
        Rectangle srcRect = new Rectangle(0, 0, 2, 40);
        Vector2 origin = Vector2.Zero;
        Vector2 screenPos = Main.screenPosition;
        float scrX = screenPos.X;
        float scrY = screenPos.Y;
        float scrW = Main.screenWidth;
        float scrH = Main.screenHeight;

        float cullMinX = scrX - CullMarginSidePx;
        float cullMaxX = scrX + scrW + CullMarginSidePx;
        float cullMinY = scrY - CullMarginTopPx;
        float cullMaxY = scrY + scrH + CullMarginBottomPx;

        float drawMinX = scrX - DrawMarginPx;
        float drawMaxX = scrX + scrW + DrawMarginPx;
        float drawMinY = scrY - DrawMarginPx;
        float drawMaxY = scrY + scrH + DrawMarginPx;

        float shimmerAlpha = Main.shimmerAlpha;
        bool applyShimmer = shimmerAlpha > 0f;
        float shimmerMul = 1f - shimmerAlpha;

        Rain[] rains = Main.rain;
        int limit = Math.Min(rains.Length, Main.maxRain);
        SpriteBatch sb = Main.spriteBatch;
        int activeRemaining = 0;

        for (int i = 0; i < limit; i++)
        {
            Rain r = rains[i];
            if (r is null || !r.active)
                continue;

            float rx = r.position.X;
            float ry = r.position.Y;

            // Far off-screen (outside menu): skip draw AND collision/splash update.
            if (!gameMenu && (rx < cullMinX || rx > cullMaxX || ry < cullMinY || ry > cullMaxY))
            {
                r.active = false;
                RainCulled++;
                continue;
            }

            activeRemaining++;

            // Approaching viewport (or boss auto-boost rain suppression): update physics without wasting Lighting/Draw calls.
            if (suppressRainDrawForBoss || rx < drawMinX || rx > drawMaxX || ry < drawMinY || ry > drawMaxY)
            {
                RainSkippedDraw++;
                if (shouldUpdate)
                    r.Update();
                continue;
            }

            int tx = ((int)(rx + 4f)) >> 4;
            int ty = ((int)(ry + 4f)) >> 4;
            Color color = Lighting.GetColor(tx, ty) * 0.85f;
            if (applyShimmer)
                color *= shimmerMul;

            if ((color.PackedValue & 0x00FFFFFFu) != 0u)
            {
                Texture2D? tex;
                if (r.waterStyle >= 15)
                {
                    waterStyles ??= LoaderManager.Get<WaterStylesLoader>();
                    tex = waterStyles.Get(r.waterStyle)?.GetRainTexture()?.Value;
                }
                else
                {
                    tex = vanillaRainTex;
                }

                if (tex is not null)
                {
                    srcRect.X = r.type * 4;
                    sb.Draw(
                        tex,
                        r.position - screenPos,
                        srcRect,
                        color,
                        r.rotation,
                        origin,
                        r.scale,
                        SpriteEffects.None,
                        0f);
                    RainDrawn++;
                }
            }
            else
            {
                RainSkippedDraw++;
            }

            if (shouldUpdate)
                r.Update();
        }

        _lastActiveRain = activeRemaining;
        TimeLogger.DetailedDrawTime(23);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ClassifyRainDropTest(
        float x, float y, float scrX, float scrY, float scrW, float scrH, bool gameMenu)
    {
        // Returns: 0 = draw+update, 1 = skip draw (update only), 2 = cull (deactivate)
        if (!gameMenu &&
            (x < scrX - CullMarginSidePx || x > scrX + scrW + CullMarginSidePx ||
             y < scrY - CullMarginTopPx || y > scrY + scrH + CullMarginBottomPx))
        {
            return 2;
        }
        if (x < scrX - DrawMarginPx || x > scrX + scrW + DrawMarginPx ||
            y < scrY - DrawMarginPx || y > scrY + scrH + DrawMarginPx)
        {
            return 1;
        }
        return 0;
    }
}

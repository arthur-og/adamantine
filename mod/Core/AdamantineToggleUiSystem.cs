#nullable enable
using System;
using System.Collections.Generic;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace Adamantine.Core;

/// <summary>
/// Optional draggable floating HUD button using Adamantine's logo to toggle all
/// optimizations and P/E-core isolation ON/OFF live (zero reload) for A/B FPS checks.
/// Enabled via Mod Configuration (ShowToggleButton) or /adamantine button on.
/// </summary>
public sealed class AdamantineToggleUiSystem : ModSystem
{
    private const int ButtonSize = 44;
    private const int BorderPad = 2;
    private const int ScreenMargin = 8;

    private const string TooltipOn =
        "Adamantine: ON (Accelerated)\nLeft-click: Disable (Vanilla A/B)\nRight-drag: Move button";
    private const string TooltipOff =
        "Adamantine: OFF (Vanilla)\nLeft-click: Enable Adamantine\nRight-drag: Move button";

    private static Texture2D? _logoTexture;
    private static bool _logoLoadAttempted;
    private static Vector2 _buttonPos;
    private static bool _posInitialized;
    private static bool _dragging;
    private static Vector2 _dragOffset;

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _logoTexture = null;
        _logoLoadAttempted = false;
        _posInitialized = false;
        _dragging = false;
    }

    public override void Unload()
    {
        Texture2D? tex = _logoTexture;
        _logoTexture = null;
        _logoLoadAttempted = false;
        _posInitialized = false;
        _dragging = false;
        if (tex is not null && !Main.dedServ)
        {
            Main.QueueMainThreadAction(() =>
            {
                try { tex.Dispose(); } catch { /* ignore */ }
            });
        }
    }

    public override void OnWorldUnload()
    {
        _dragging = false;
    }

    private static Texture2D? EnsureLogoTexture()
    {
        if (_logoTexture is not null && !_logoTexture.IsDisposed)
            return _logoTexture;
        if (_logoLoadAttempted)
            return null;

        try
        {
            GraphicsDevice? gd = Main.graphics?.GraphicsDevice;
            Mod? mod = Adamantine.Instance;
            if (gd is null || mod is null)
                return null;

            _logoLoadAttempted = true;
            if (!mod.FileExists("icon.png"))
                return null;

            using var stream = mod.GetFileStream("icon.png");
            Texture2D tex = Texture2D.FromStream(gd, stream);
            // Zero RGB on fully transparent pixels & premultiply alpha for crisp UI blending
            int count = tex.Width * tex.Height;
            if (count > 0 && count <= 65536)
            {
                var pixels = new Color[count];
                tex.GetData(pixels);
                bool changed = false;
                for (int i = 0; i < pixels.Length; i++)
                {
                    Color p = pixels[i];
                    if (p.A == 0 && (p.PackedValue & 0x00FFFFFFu) != 0u)
                    {
                        pixels[i] = Color.Transparent;
                        changed = true;
                    }
                    else if (p.A < 255 && p.A > 0)
                    {
                        float a = p.A / 255f;
                        pixels[i] = new Color((byte)(p.R * a), (byte)(p.G * a), (byte)(p.B * a), p.A);
                        changed = true;
                    }
                }
                if (changed)
                    tex.SetData(pixels);
            }
            _logoTexture = tex;
            return tex;
        }
        catch
        {
            _logoTexture = null;
            return null;
        }
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
    {
        if (Main.dedServ || Main.gameMenu || Main.hideUI || Main.mapFullscreen || !AdamantineConfig.ShowToggleButtonEnabled)
        {
            _dragging = false;
            return;
        }

        int idx = layers.FindIndex(static l => l.Name == "Vanilla: Mouse Text");
        if (idx >= 0)
        {
            layers.Insert(
                idx,
                new LegacyGameInterfaceLayer(
                    "Adamantine: Master Toggle Button",
                    DrawToggleButton,
                    InterfaceScaleType.UI));
        }
    }

    internal static Vector2 ClampButtonPosition(Vector2 pos, int screenW, int screenH, int size)
    {
        float maxX = Math.Max(ScreenMargin, screenW - size - ScreenMargin);
        float maxY = Math.Max(ScreenMargin, screenH - size - ScreenMargin);
        return new Vector2(
            Math.Clamp(pos.X, ScreenMargin, maxX),
            Math.Clamp(pos.Y, ScreenMargin, maxY));
    }

    private static bool DrawToggleButton()
    {
        if (!AdamantineConfig.ShowToggleButtonEnabled || Main.gameMenu || Main.hideUI || Main.mapFullscreen || Main.spriteBatch is null)
        {
            _dragging = false;
            return true;
        }

        int sw = Main.screenWidth;
        int sh = Main.screenHeight;
        if (!_posInitialized)
        {
            _buttonPos = ClampButtonPosition(new Vector2(sw - 360, 16), sw, sh, ButtonSize);
            _posInitialized = true;
        }
        else
        {
            _buttonPos = ClampButtonPosition(_buttonPos, sw, sh, ButtonSize);
        }

        var bounds = new Rectangle((int)_buttonPos.X, (int)_buttonPos.Y, ButtonSize, ButtonSize);
        bool hovered = bounds.Contains(Main.mouseX, Main.mouseY);

        if (hovered || _dragging)
        {
            if (Main.LocalPlayer is not null)
                Main.LocalPlayer.mouseInterface = true;
        }

        if (hovered && Main.mouseRight && Main.mouseRightRelease)
        {
            _dragging = true;
            _dragOffset = new Vector2(Main.mouseX - _buttonPos.X, Main.mouseY - _buttonPos.Y);
        }

        if (_dragging)
        {
            if (Main.mouseRight)
            {
                _buttonPos = ClampButtonPosition(
                    new Vector2(Main.mouseX, Main.mouseY) - _dragOffset,
                    sw,
                    sh,
                    ButtonSize);
                bounds = new Rectangle((int)_buttonPos.X, (int)_buttonPos.Y, ButtonSize, ButtonSize);
            }
            else
            {
                _dragging = false;
            }
        }
        else if (hovered && Main.mouseLeft && Main.mouseLeftRelease)
        {
            ToggleMasterWithFeedback(!AdamantineConfig.MasterEnabled);
        }

        bool enabled = AdamantineConfig.MasterEnabled;
        SpriteBatch sb = Main.spriteBatch;
        Texture2D pixel = TextureAssets.MagicPixel.Value;

        var borderRect = new Rectangle(
            bounds.X - BorderPad,
            bounds.Y - BorderPad,
            bounds.Width + BorderPad * 2,
            bounds.Height + BorderPad * 2);
        Color borderColor = enabled
            ? (hovered ? new Color(255, 85, 110, 255) : new Color(220, 48, 72, 240))
            : (hovered ? new Color(145, 145, 165, 240) : new Color(95, 95, 112, 210));
        sb.Draw(pixel, borderRect, borderColor);
        sb.Draw(pixel, bounds, new Color(18, 12, 18, 225));

        int inset = hovered ? 1 : 2;
        var logoRect = new Rectangle(
            bounds.X + inset,
            bounds.Y + inset,
            bounds.Width - inset * 2,
            bounds.Height - inset * 2);
        Texture2D? logo = EnsureLogoTexture();
        if (logo is not null)
        {
            Color logoTint = enabled ? Color.White : new Color(110, 110, 120, 185);
            sb.Draw(logo, logoRect, logoTint);
        }
        else
        {
            sb.Draw(pixel, logoRect, enabled ? new Color(220, 48, 72, 220) : new Color(90, 90, 100, 185));
        }

        // Bottom-right status dot (10x10 dark ring + 6x6 green/red dot)
        var dotRing = new Rectangle(bounds.Right - 11, bounds.Bottom - 11, 10, 10);
        var dotCore = new Rectangle(bounds.Right - 9, bounds.Bottom - 9, 6, 6);
        sb.Draw(pixel, dotRing, new Color(14, 10, 16, 245));
        sb.Draw(pixel, dotCore, enabled ? new Color(70, 245, 115, 255) : new Color(225, 65, 65, 240));

        if (hovered && !_dragging)
            Main.instance.MouseText(enabled ? TooltipOn : TooltipOff);

        return true;
    }

    internal static void ToggleMasterWithFeedback(bool next)
    {
        AdamantineConfig.SetMasterEnabled(next);

        FastLightSystem.ResetErrors();
        FastScanSystem.ResetStats();
        FastColorSliceSystem.ResetStats();
        FastPlotTileSystem.ResetStats();
        FastRenderBlackSystem.ResetStats();
        FastBlackSolidCullSystem.ResetStats();
        FastSlicedTileSystem.ResetStats();
        FastLiquidSystem.ResetStats();
        FastAllocHooksSystem.ResetStats();
        FastBackgroundCullSystem.ResetStats();
        FastDustSystem.ResetStats();
        FastWeatherSystem.ResetStats();
        SpatialGridSystem.ResetStats();
        FastChatTextSystem.ResetStats();
        FastSoundSystem.ResetStats();
        FastModCompatSystem.ResetStats();

        if (!Main.dedServ)
        {
            SoundEngine.PlaySound(SoundID.MenuTick);
            if (!Main.gameMenu)
            {
                if (next)
                    Main.NewText("[Adamantine] ON — all optimizations + P/E-core isolation active.", Color.LightGreen);
                else
                    Main.NewText("[Adamantine] OFF — vanilla pass-through active (live A/B comparison).", Color.Orange);
            }
        }
    }
}

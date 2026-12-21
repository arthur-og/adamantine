#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI.Chat;

namespace Adamantine.Core;

/// <summary>
/// Eliminates massive per-frame Regex.Split / String.Split / List&lt;TextSnippet&gt; GC allocations in
/// Terraria.UI.Chat.ChatManager for plain single-line strings (no '[' chat tag and no '\n'/'\r').
/// Proven #2 in-game GC allocation source via gc-verbose profiling (~12.8% of in-game allocs:
/// Regex.Split 6.6%, String.SplitInternal 3.6%, ParseMessage 2.6%).
/// Zero visual change; wraps, tagged strings, and newlines delegate straight to vanilla.
/// </summary>
public sealed class FastChatTextSystem : ModSystem
{
    private delegate Vector2 OrigDrawString(
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        bool ignoreColors);

    private delegate Vector2 HookDrawString(
        OrigDrawString orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        bool ignoreColors);

    private delegate Vector2 OrigDrawStringWithShadow(
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private delegate Vector2 HookDrawStringWithShadow(
        OrigDrawStringWithShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private delegate void OrigDrawStringShadow(
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private delegate void HookDrawStringShadow(
        OrigDrawStringShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private static readonly char[] SpecialChatChars = { '[', '\n', '\r' };

    private static Hook? _drawHook;
    private static Hook? _drawWithShadowHook;
    private static Hook? _drawShadowHook;

    internal static int HookedCount { get; private set; }
    internal static long FastPathDraws { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        HookedCount = 0;
        FastPathDraws = 0;

        Type cm = typeof(ChatManager);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public;

        TryHook(
            cm.GetMethod(
                nameof(ChatManager.DrawColorCodedString),
                flags,
                null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(string),
                    typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2),
                    typeof(float), typeof(bool),
                },
                null),
            (HookDrawString)OnDrawColorCodedString,
            out _drawHook,
            "ChatManager.DrawColorCodedString");

        TryHook(
            cm.GetMethod(
                nameof(ChatManager.DrawColorCodedStringWithShadow),
                flags,
                null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(string),
                    typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2),
                    typeof(float), typeof(float),
                },
                null),
            (HookDrawStringWithShadow)OnDrawColorCodedStringWithShadow,
            out _drawWithShadowHook,
            "ChatManager.DrawColorCodedStringWithShadow");

        TryHook(
            cm.GetMethod(
                nameof(ChatManager.DrawColorCodedStringShadow),
                flags,
                null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(string),
                    typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2),
                    typeof(float), typeof(float),
                },
                null),
            (HookDrawStringShadow)OnDrawColorCodedStringShadow,
            out _drawShadowHook,
            "ChatManager.DrawColorCodedStringShadow");

        if (HookedCount > 0)
            Mod.Logger.Info($"[Adamantine] FastChatText: zero-alloc plain-text fast-path active ({HookedCount}/3 ChatManager hooks).");
    }

    public override void Unload()
    {
        _drawHook?.Dispose();
        _drawHook = null;
        _drawWithShadowHook?.Dispose();
        _drawWithShadowHook = null;
        _drawShadowHook?.Dispose();
        _drawShadowHook = null;
        HookedCount = 0;
        FastPathDraws = 0;
    }

    internal static void ResetStats()
    {
        FastPathDraws = 0;
    }

    private void TryHook(MethodInfo? target, Delegate hookDelegate, out Hook? hook, string label)
    {
        hook = null;
        if (target is null)
            return;

        try
        {
            hook = new Hook(target, hookDelegate);
            HookedCount++;
        }
        catch (Exception ex)
        {
            Mod.Logger.Debug($"[Adamantine] FastChatText skipped {label}: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsPlainSingleLine(string? text) =>
        !string.IsNullOrEmpty(text) && text.AsSpan().IndexOfAny(SpecialChatChars) < 0;

    private static Vector2 OnDrawColorCodedString(
        OrigDrawString orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        bool ignoreColors)
    {
        if (AdamantineConfig.MasterEnabled &&
            maxWidth < 0f &&
            spriteBatch is not null &&
            font is not null &&
            IsPlainSingleLine(text))
        {
            spriteBatch.DrawString(font, text, position, baseColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
            FastPathDraws++;
            return font.MeasureString(text) * baseScale;
        }

        return orig(spriteBatch!, font!, text, position, baseColor, rotation, origin, baseScale, maxWidth, ignoreColors);
    }

    private static Vector2 OnDrawColorCodedStringWithShadow(
        OrigDrawStringWithShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread)
    {
        if (AdamantineConfig.MasterEnabled &&
            maxWidth < 0f &&
            spriteBatch is not null &&
            font is not null &&
            IsPlainSingleLine(text))
        {
            // Exact parity with vanilla ChatManager.DrawColorCodedStringShadow: Color.Black * (baseColor.A / 255f)
            Color shadowColor = Color.Black * (baseColor.A / 255f);
            Vector2[] dirs = ChatManager.ShadowDirections;
            for (int i = 0; i < dirs.Length; i++)
            {
                spriteBatch.DrawString(font, text, position + dirs[i] * spread, shadowColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
            }
            spriteBatch.DrawString(font, text, position, baseColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
            FastPathDraws++;
            return font.MeasureString(text) * baseScale;
        }

        return orig(spriteBatch!, font!, text, position, baseColor, rotation, origin, baseScale, maxWidth, spread);
    }

    private static void OnDrawColorCodedStringShadow(
        OrigDrawStringShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        string text,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread)
    {
        if (AdamantineConfig.MasterEnabled &&
            maxWidth < 0f &&
            spriteBatch is not null &&
            font is not null &&
            IsPlainSingleLine(text))
        {
            Vector2[] dirs = ChatManager.ShadowDirections;
            for (int i = 0; i < dirs.Length; i++)
            {
                spriteBatch.DrawString(font, text, position + dirs[i] * spread, baseColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
            }
            FastPathDraws++;
            return;
        }

        orig(spriteBatch!, font!, text, position, baseColor, rotation, origin, baseScale, maxWidth, spread);
    }
}

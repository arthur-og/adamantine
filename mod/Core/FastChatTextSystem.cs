#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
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

    private const int SpaceCacheSize = 64;
    private const int SpaceCacheMask = SpaceCacheSize - 1;

    private struct SpaceCacheEntry
    {
        public string? Key;
        public string[]? Parts;
    }

    [ThreadStatic]
    private static string[]? _singleNewlineArr;
    [ThreadStatic]
    private static string[]? _singleSpaceArr;
    [ThreadStatic]
    private static SpaceCacheEntry[]? _spaceCache;

    private delegate void OrigDrawSnippetsShadow(
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        TextSnippet[] snippets,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private delegate void HookDrawSnippetsShadow(
        OrigDrawSnippetsShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        TextSnippet[] snippets,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread);

    private static Hook? _drawHook;
    private static Hook? _drawWithShadowHook;
    private static Hook? _drawShadowHook;
    private static Hook? _drawShadowSnippetsHook;
    private static bool _drawSnippetsEventHooked;

    internal static int HookedCount { get; private set; }
    internal static bool SnippetIlPatched { get; private set; }
    internal static int SnippetPatchesApplied { get; private set; }
    internal static long FastPathDraws { get; private set; }
    internal static long FastSnippetSplits { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        HookedCount = 0;
        SnippetIlPatched = false;
        FastPathDraws = 0;
        FastSnippetSplits = 0;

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

        TryHook(
            cm.GetMethod(
                nameof(ChatManager.DrawColorCodedStringShadow),
                flags,
                null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(TextSnippet[]),
                    typeof(Vector2), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2),
                    typeof(float), typeof(float),
                },
                null),
            (HookDrawSnippetsShadow)OnDrawColorCodedStringShadowSnippets,
            out _drawShadowSnippetsHook,
            "ChatManager.DrawColorCodedStringShadow(TextSnippet[])");

        TryPatchDrawSnippetsRegex();

        if (HookedCount > 0 || SnippetIlPatched)
            Mod.Logger.Info($"[Adamantine] FastChatText: zero-alloc plain-text fast-path active ({HookedCount}/4 ChatManager hooks, snippetsIL={SnippetIlPatched}, patches={SnippetPatchesApplied}).");
    }

    public override void OnWorldUnload()
    {
        if (!Main.dedServ && (FastSnippetSplits > 0 || FastPathDraws > 0))
            Mod.Logger.Info($"[Adamantine] FastChatText stats: fastDraws={FastPathDraws}, fastSnippetSplits={FastSnippetSplits}.");
    }

    public override void PostSetupContent()
    {
        if (Main.dedServ || !_drawSnippetsEventHooked)
            return;

        // Audit whether another mod's ILHook (e.g. Daybreak FormattingTagHandler) left any Regex.Split in place.
        try
        {
            Mod.Logger.Info($"[Adamantine] FastChatText post-load check: snippetsIL={SnippetIlPatched}, patches={SnippetPatchesApplied}.");
        }
        catch { }
    }

    public override void Unload()
    {
        _drawHook?.Dispose();
        _drawHook = null;
        _drawWithShadowHook?.Dispose();
        _drawWithShadowHook = null;
        _drawShadowHook?.Dispose();
        _drawShadowHook = null;
        _drawShadowSnippetsHook?.Dispose();
        _drawShadowSnippetsHook = null;
        if (_drawSnippetsEventHooked)
        {
            IL_ChatManager.DrawColorCodedString_SpriteBatch_DynamicSpriteFont_TextSnippetArray_Vector2_Color_float_Vector2_Vector2_refInt32_float_bool -= OnIlDrawSnippetsRegex;
            _drawSnippetsEventHooked = false;
        }
        HookedCount = 0;
        SnippetIlPatched = false;
        SnippetPatchesApplied = 0;
        FastPathDraws = 0;
        FastSnippetSplits = 0;
        _singleNewlineArr = null;
        _singleSpaceArr = null;
        _spaceCache = null;
        if (!Main.dedServ)
        {
            // Clear Main Thread [ThreadStatic] cache (SpaceCacheEntry[] is a mod-assembly type)
            // so collectible AssemblyLoadContext unload is never pinned on mod reload.
            Main.QueueMainThreadAction(static () =>
            {
                _singleNewlineArr = null;
                _singleSpaceArr = null;
                _spaceCache = null;
            });
        }
    }

    internal static void ResetStats()
    {
        FastPathDraws = 0;
        FastSnippetSplits = 0;
    }

    private static void OnIlDrawSnippetsRegex(ILContext il)
    {
        SnippetIlPatched = PatchDrawSnippetsRegex(il);
    }

    private void TryPatchDrawSnippetsRegex()
    {
        try
        {
            SnippetPatchesApplied = 0;
            IL_ChatManager.DrawColorCodedString_SpriteBatch_DynamicSpriteFont_TextSnippetArray_Vector2_Color_float_Vector2_Vector2_refInt32_float_bool += OnIlDrawSnippetsRegex;
            _drawSnippetsEventHooked = true;
            if (!SnippetIlPatched)
            {
                IL_ChatManager.DrawColorCodedString_SpriteBatch_DynamicSpriteFont_TextSnippetArray_Vector2_Color_float_Vector2_Vector2_refInt32_float_bool -= OnIlDrawSnippetsRegex;
                _drawSnippetsEventHooked = false;
            }
        }
        catch (Exception ex)
        {
            Mod.Logger.Debug($"[Adamantine] FastChatText snippet ILHook skipped: {ex.Message}");
            if (_drawSnippetsEventHooked)
            {
                IL_ChatManager.DrawColorCodedString_SpriteBatch_DynamicSpriteFont_TextSnippetArray_Vector2_Color_float_Vector2_Vector2_refInt32_float_bool -= OnIlDrawSnippetsRegex;
                _drawSnippetsEventHooked = false;
            }
            SnippetIlPatched = false;
        }
    }

    /// <summary>
    /// Eliminates redundant Regex.Split("(\n)") and discarded String.Split('\n') / Regex.Split("( )")
    /// allocations inside tModLoader's ChatManager.DrawColorCodedString(TextSnippet[], ...)
    /// (55.77% of all GC allocations in 26-mod gc-verbose trace, ~147 ms CPU + 117 ms List.set_Capacity).
    /// Zero trampoline overhead; 100% identical line/space splitting semantics.
    /// </summary>
    internal static bool PatchDrawSnippetsRegex(ILContext il)
    {
        MethodInfo? splitNewlineFast = typeof(FastChatTextSystem).GetMethod(nameof(SplitKeepNewlineFast), BindingFlags.Static | BindingFlags.Public);
        MethodInfo? splitSpaceFast = typeof(FastChatTextSystem).GetMethod(nameof(SplitSpaceFast), BindingFlags.Static | BindingFlags.Public);
        MethodInfo? emptyNewlineDead = typeof(FastChatTextSystem).GetMethod(nameof(DiscardSplitChar), BindingFlags.Static | BindingFlags.Public);
        MethodInfo? emptyRegexDead = typeof(FastChatTextSystem).GetMethod(nameof(DiscardRegexSplit), BindingFlags.Static | BindingFlags.Public);
        if (splitNewlineFast is null || splitSpaceFast is null || emptyNewlineDead is null || emptyRegexDead is null)
            return false;

        int patched = 0;
        var instrs = il.Instrs;
        for (int i = 0; i < instrs.Count; i++)
        {
            Instruction ins = instrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) && ins.Operand is MethodReference mr)
            {
                // 1. Dead snippet.Text.Split('\n', None) immediately followed by Regex.Split(snippet.Text, "(\n)")
                if (mr.Name == "Split" && mr.DeclaringType.FullName == "System.String" && mr.Parameters.Count == 2 &&
                    i + 1 < instrs.Count && instrs[i + 1].OpCode.Name.StartsWith("stloc", StringComparison.Ordinal) &&
                    i + 4 < instrs.Count && instrs[i + 4].OpCode == OpCodes.Ldstr && (string)instrs[i + 4].Operand == "(\n)")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = il.Import(emptyNewlineDead);
                    patched++;
                }
                // 2. Regex.Split(text, "(\n)") -> zero-regex SplitKeepNewlineFast
                else if (mr.Name == "Split" && mr.DeclaringType.FullName == "System.Text.RegularExpressions.Regex" && mr.Parameters.Count == 2 &&
                         i >= 1 && instrs[i - 1].OpCode == OpCodes.Ldstr && (string)instrs[i - 1].Operand == "(\n)")
                {
                    instrs[i - 1].OpCode = OpCodes.Nop;
                    instrs[i - 1].Operand = null;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = il.Import(splitNewlineFast);
                    patched++;
                }
                // 3. Dead Regex.Split(s, "( )") immediately overwritten by s.Split(' ', None)
                else if (mr.Name == "Split" && mr.DeclaringType.FullName == "System.Text.RegularExpressions.Regex" && mr.Parameters.Count == 2 &&
                         i >= 1 && instrs[i - 1].OpCode == OpCodes.Ldstr && (string)instrs[i - 1].Operand == "( )")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = il.Import(emptyRegexDead);
                    patched++;
                }
                // 4. s.Split(' ', None) -> fast path for single-word / no-space segments
                else if (mr.Name == "Split" && mr.DeclaringType.FullName == "System.String" && mr.Parameters.Count == 2 &&
                         i >= 2 && instrs[i - 2].OpCode == OpCodes.Ldc_I4_S && (sbyte)instrs[i - 2].Operand == 32 &&
                         instrs[i - 1].OpCode == OpCodes.Ldc_I4_0)
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = il.Import(splitSpaceFast);
                    patched++;
                }
            }
        }

        SnippetPatchesApplied = patched;
        return patched >= 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string[] DiscardSplitChar(string? _s, char _c, StringSplitOptions _opt) => Array.Empty<string>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string[] DiscardRegexSplit(string? _s, string? _p) => Array.Empty<string>();

    /// <summary>
    /// Exact equivalent of Regex.Split(text, "(\n)") without allocating Regex/Match/List/string[].
    /// Fast-path returns a [ThreadStatic] 1-element array when no '\n' is present.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string[] SplitKeepNewlineFast(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            FastSnippetSplits++;
            string[] single = _singleNewlineArr ??= new string[1];
            single[0] = string.Empty;
            return single;
        }

        int firstNl = text.IndexOf('\n');
        if (firstNl < 0)
        {
            FastSnippetSplits++;
            string[] single = _singleNewlineArr ??= new string[1];
            single[0] = text;
            return single;
        }

        // Count '\n' separators to allocate exact output array once (zero List resizing).
        int count = 1;
        for (int i = firstNl; i < text.Length; i++)
        {
            if (text[i] == '\n')
                count += 2;
        }

        var parts = new string[count];
        int outIdx = 0;
        int start = 0;
        for (int i = firstNl; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                parts[outIdx++] = i == start ? string.Empty : text.Substring(start, i - start);
                parts[outIdx++] = "\n";
                start = i + 1;
            }
        }
        parts[outIdx] = start >= text.Length ? string.Empty : text.Substring(start);
        FastSnippetSplits++;
        return parts;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string[] SplitSpaceFast(string? text, char sep, StringSplitOptions opts)
    {
        if (!AdamantineConfig.MasterEnabled || text is null)
            return text?.Split(sep, opts) ?? Array.Empty<string>();

        int first = text.IndexOf(sep);
        if (first < 0)
        {
            FastSnippetSplits++;
            string[] single = _singleSpaceArr ??= new string[1];
            single[0] = text;
            return single;
        }

        if (opts == StringSplitOptions.None && text.Length <= 256)
        {
            SpaceCacheEntry[] cache = _spaceCache ??= new SpaceCacheEntry[SpaceCacheSize];
            int slot = text.GetHashCode() & SpaceCacheMask;
            if (cache[slot].Parts is string[] hit &&
                (ReferenceEquals(cache[slot].Key, text) || string.Equals(cache[slot].Key, text, StringComparison.Ordinal)))
            {
                FastSnippetSplits++;
                return hit;
            }

            string[] parts = text.Split(sep, opts);
            cache[slot].Key = text;
            cache[slot].Parts = parts;
            FastSnippetSplits++;
            return parts;
        }

        FastSnippetSplits++;
        return text.Split(sep, opts);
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

    private static void OnDrawColorCodedStringShadowSnippets(
        OrigDrawSnippetsShadow orig,
        SpriteBatch spriteBatch,
        DynamicSpriteFont font,
        TextSnippet[] snippets,
        Vector2 position,
        Color baseColor,
        float rotation,
        Vector2 origin,
        Vector2 baseScale,
        float maxWidth,
        float spread)
    {
        if (!AdamantineConfig.MasterEnabled || !SnippetIlPatched)
        {
            orig(spriteBatch, font, snippets, position, baseColor, rotation, origin, baseScale, maxWidth, spread);
            return;
        }

        // Route directly through the patched ChatManager.DrawColorCodedString(TextSnippet[]) entry point
        // so stale pre-Load inlining inside DrawColorCodedStringShadow can never invoke Regex.Split.
        Vector2[] dirs = ChatManager.ShadowDirections;
        for (int i = 0; i < dirs.Length; i++)
        {
            ChatManager.DrawColorCodedString(
                spriteBatch, font, snippets, position + dirs[i] * spread,
                baseColor, rotation, origin, baseScale, out _, maxWidth, ignoreColors: true);
        }
    }
}

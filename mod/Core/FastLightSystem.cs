#nullable enable
using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Hooks Terraria.Graphics.Light.LightMap.Blur to execute the AoSoA SIMD Rust kernel
/// with automatic vanilla fallback and a built-in frame-by-frame numerical parity validator.
/// </summary>
public sealed class FastLightSystem : ModSystem
{
    private const int MaxConsecutiveErrors = 3;

    private static Func<LightMap, Vector3[]?>? _getColors;
    private static Func<LightMap, LightMaskMode[]?>? _getMask;
    private static bool _reflectionReady;

    // Reusable scratch buffer exclusively for ParityDebugMode (never allocated in normal mode)
    private static Vector3[]? _parityClone;

    internal static bool SessionDisabledByError { get; private set; }
    internal static int ConsecutiveErrors { get; private set; }
    internal static long NativeFrames { get; private set; }
    internal static long FallbackFrames { get; private set; }

    // Lightweight rolling timing telemetry (zero heap allocation)
    internal static double LastBlurUs { get; private set; }
    internal static double AvgBlurUs { get; private set; }
    internal static int LastWidth { get; private set; }
    internal static int LastHeight { get; private set; }

    // Parity statistics
    internal static long ParitySamples { get; private set; }
    internal static float ParityLastMaxError { get; private set; }
    internal static float ParityWorstMaxError { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        SessionDisabledByError = false;
        ConsecutiveErrors = 0;
        NativeFrames = 0;
        FallbackFrames = 0;
        LastBlurUs = 0.0;
        AvgBlurUs = 0.0;
        LastWidth = 0;
        LastHeight = 0;
        ResetParityStats();

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo? colorsField = typeof(LightMap).GetField("_colors", flags);
        FieldInfo? maskField = typeof(LightMap).GetField("_mask", flags);
        if (colorsField is not null && maskField is not null)
        {
            _getColors = CompileFieldGetter<LightMap, Vector3[]?>(colorsField);
            _getMask = CompileFieldGetter<LightMap, LightMaskMode[]?>(maskField);
            _reflectionReady = true;
        }
        else
        {
            _reflectionReady = false;
            Mod.Logger.Warn("[Adamantine] Could not bind LightMap._colors/_mask via reflection; FastLight will fall back to vanilla.");
        }

        On_LightMap.Blur += OnLightMapBlur;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_LightMap.Blur -= OnLightMapBlur;
        }

        _getColors = null;
        _getMask = null;
        _reflectionReady = false;
        _parityClone = null;
    }

    private static Func<TObj, TField> CompileFieldGetter<TObj, TField>(FieldInfo field)
    {
        ParameterExpression param = Expression.Parameter(typeof(TObj), "obj");
        MemberExpression access = Expression.Field(param, field);
        return Expression.Lambda<Func<TObj, TField>>(access, param).Compile();
    }

    internal static void ResetErrors()
    {
        SessionDisabledByError = false;
        ConsecutiveErrors = 0;
    }

    internal static void ResetParityStats()
    {
        ParitySamples = 0;
        ParityLastMaxError = 0f;
        ParityWorstMaxError = 0f;
    }

    private static unsafe void OnLightMapBlur(On_LightMap.orig_Blur orig, LightMap self)
    {
        var cfg = AdamantineConfig.Instance;
        bool enabled = cfg is null || cfg.EnableFastLight;
        bool parityMode = cfg is not null && cfg.ParityDebugMode;

        if (!enabled || SessionDisabledByError || !_reflectionReady || !EngineHost.IsInitialized)
        {
            LightMapAccess.InvalidateGridCache();
            FallbackFrames++;
            orig(self);
            return;
        }
        LightMapAccess.InvalidateGridCache();

        int width = self.Width;
        int height = self.Height;
        int expectedLen = width * height;
        if (width <= 0 || height <= 0)
        {
            FallbackFrames++;
            orig(self);
            return;
        }

        Vector3[]? colors = _getColors!(self);
        LightMaskMode[]? mask = _getMask!(self);
        if (colors is null || mask is null || colors.Length < expectedLen || mask.Length < expectedLen)
        {
            FallbackFrames++;
            orig(self);
            return;
        }

        // Build 5-entry LightMaskMode decay LUT on the stack (zero heap allocation)
        Vector3* decays = stackalloc Vector3[5];
        float air = self.LightDecayThroughAir;
        float solid = self.LightDecayThroughSolid;
        decays[(int)LightMaskMode.None] = new Vector3(air, air, air);
        decays[(int)LightMaskMode.Solid] = new Vector3(solid, solid, solid);
        decays[(int)LightMaskMode.Water] = self.LightDecayThroughWater;
        decays[(int)LightMaskMode.Honey] = self.LightDecayThroughHoney;
        decays[4] = new Vector3(solid, solid, solid);

        uint passes = (uint)Math.Clamp(cfg?.LightBlurPasses ?? 2, 1, 3);
        float cutoff = Math.Clamp(cfg?.LightZeroCutoff ?? 0.0185f, 0f, 0.1f);

        if (parityMode)
        {
            RunParityComparison(orig, self, colors, mask, decays, width, height, expectedLen, passes, cutoff);
            return;
        }

        fixed (Vector3* pColors = colors)
        fixed (LightMaskMode* pMask = mask)
        {
            long t0 = Stopwatch.GetTimestamp();
            if (EngineHost.TryLightBlur(pColors, (byte*)pMask, decays, width, height, passes, cutoff, out int code))
            {
                double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
                LastBlurUs = us;
                AvgBlurUs = NativeFrames == 0 ? us : AvgBlurUs * 0.95 + us * 0.05;
                LastWidth = width;
                LastHeight = height;
                ConsecutiveErrors = 0;
                NativeFrames++;
                return;
            }

            HandleNativeError(code);
        }

        FallbackFrames++;
        orig(self);
    }

    private static unsafe void RunParityComparison(
        On_LightMap.orig_Blur orig,
        LightMap self,
        Vector3[] colors,
        LightMaskMode[] mask,
        Vector3* decays,
        int width,
        int height,
        int expectedLen,
        uint passes,
        float cutoff)
    {
        if (_parityClone is null || _parityClone.Length < expectedLen)
        {
            _parityClone = new Vector3[expectedLen];
        }

        Array.Copy(colors, 0, _parityClone, 0, expectedLen);

        // Run vanilla first so the player always sees 100% vanilla lighting during validation
        orig(self);

        fixed (Vector3* pClone = _parityClone)
        fixed (LightMaskMode* pMask = mask)
        {
            if (!EngineHost.TryLightBlur(pClone, (byte*)pMask, decays, width, height, passes, cutoff, out int code))
            {
                HandleNativeError(code);
                return;
            }
        }

        float maxErr = 0f;
        for (int i = 0; i < expectedLen; i++)
        {
            Vector3 diff = colors[i] - _parityClone[i];
            float e = MathF.Max(MathF.Abs(diff.X), MathF.Max(MathF.Abs(diff.Y), MathF.Abs(diff.Z)));
            if (e > maxErr)
                maxErr = e;
        }

        ParitySamples++;
        ParityLastMaxError = maxErr;
        if (maxErr > ParityWorstMaxError)
            ParityWorstMaxError = maxErr;
    }

    private static void HandleNativeError(int code)
    {
        ConsecutiveErrors++;
        if (ConsecutiveErrors >= MaxConsecutiveErrors)
        {
            SessionDisabledByError = true;
            Adamantine.Instance?.Logger.Error(
                $"[Adamantine] FastLight auto-disabled after {ConsecutiveErrors} native errors (last code={code}). Falling back to vanilla.");
        }
    }
}

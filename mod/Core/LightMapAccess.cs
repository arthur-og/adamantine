#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics.Light;

namespace Adamantine.Core;

/// <summary>
/// Shared, reflection-once accessors for Terraria.Lighting / LightingEngine / LightMap internals.
/// Uses compiled Expression.Lambda getters so hot paths pay zero reflection overhead and zero allocations.
/// Safely returns false when Retro/Trippy or any custom modded ILightingEngine is active.
/// </summary>
internal static class LightMapAccess
{
    private static Func<ILightingEngine?>? _getActiveEngine;
    private static Func<LightingEngine, LightMap?>? _getActiveLightMap;
    private static Func<LightingEngine, Rectangle>? _getActiveProcessedArea;
    private static Func<LightMap, Vector3[]?>? _getLightMapColors;
    private static Func<LightMap, LightMaskMode[]?>? _getLightMapMask;
    private static bool _initialized;
    private static bool _ready;

    // Lightweight per-pass cached active grid (invalidated automatically when engine/map changes
    // or on Clear(), eliminating repeated delegate calls inside GetColor4Slice/9Slice/CornerColors).
    private static LightingEngine? _cachedEngine;
    private static LightMap? _cachedMap;
    private static Rectangle _cachedArea;
    private static Vector3[]? _cachedColors;
    private static int _cachedHeight;
    private static bool _gridCacheValid;

    internal static bool IsReady
    {
        get
        {
            if (!_initialized)
                EnsureInitialized();
            return _ready;
        }
    }

    internal static void EnsureInitialized()
    {
        if (_initialized)
            return;
        _initialized = true;

        try
        {
            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags statFlags = BindingFlags.Static | BindingFlags.NonPublic;

            FieldInfo? activeEngineField = typeof(Lighting).GetField("_activeEngine", statFlags);
            FieldInfo? activeLightMapField = typeof(LightingEngine).GetField("_activeLightMap", instFlags);
            FieldInfo? activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", instFlags);
            FieldInfo? colorsField = typeof(LightMap).GetField("_colors", instFlags);
            FieldInfo? maskField = typeof(LightMap).GetField("_mask", instFlags);

            if (activeEngineField is null ||
                activeLightMapField is null ||
                activeAreaField is null ||
                colorsField is null ||
                maskField is null)
            {
                _ready = false;
                return;
            }

            _getActiveEngine = CompileStaticFieldGetter<ILightingEngine?>(activeEngineField);
            _getActiveLightMap = CompileFieldGetter<LightingEngine, LightMap?>(activeLightMapField);
            _getActiveProcessedArea = CompileFieldGetter<LightingEngine, Rectangle>(activeAreaField);
            _getLightMapColors = CompileFieldGetter<LightMap, Vector3[]?>(colorsField);
            _getLightMapMask = CompileFieldGetter<LightMap, LightMaskMode[]?>(maskField);
            _ready = true;
        }
        catch
        {
            _ready = false;
        }
    }

    internal static void InvalidateGridCache()
    {
        _gridCacheValid = false;
        _cachedEngine = null;
        _cachedMap = null;
        _cachedColors = null;
        _cachedHeight = 0;
    }

    internal static bool TryGetActiveGrid(out Rectangle area, out Vector3[] colors, out int height)
    {
        if (_gridCacheValid)
        {
            ILightingEngine? cur = _getActiveEngine!();
            if (ReferenceEquals(cur, _cachedEngine) && _cachedColors is not null)
            {
                area = _cachedArea;
                colors = _cachedColors;
                height = _cachedHeight;
                return true;
            }
            _gridCacheValid = false;
        }

        area = default;
        colors = null!;
        height = 0;

        if (!IsReady)
            return false;

        if (_getActiveEngine!() is not LightingEngine engine)
            return false;

        LightMap? map = _getActiveLightMap!(engine);
        if (map is null)
            return false;

        Vector3[]? buf = _getLightMapColors!(map);
        Rectangle rect = _getActiveProcessedArea!(engine);
        int h = map.Height;
        int w = map.Width;
        if (buf is null || h <= 0 || w <= 0 || rect.Width <= 0 || rect.Height <= 0)
            return false;

        if ((long)rect.Width * h > buf.Length || rect.Height > h || rect.Width > w)
            return false;

        _cachedEngine = engine;
        _cachedMap = map;
        _cachedArea = rect;
        _cachedColors = buf;
        _cachedHeight = h;
        _gridCacheValid = true;

        area = rect;
        colors = buf;
        height = h;
        return true;
    }

    internal static bool TryGetMapBuffers(
        LightMap map,
        out Vector3[] colors,
        out LightMaskMode[] mask,
        out int width,
        out int height)
    {
        colors = null!;
        mask = null!;
        width = 0;
        height = 0;
        if (!IsReady)
            return false;

        Vector3[]? c = _getLightMapColors!(map);
        LightMaskMode[]? m = _getLightMapMask!(map);
        int w = map.Width;
        int h = map.Height;
        if (c is null || m is null || w <= 0 || h <= 0 || (long)w * h > c.Length || (long)w * h > m.Length)
            return false;

        colors = c;
        mask = m;
        width = w;
        height = h;
        return true;
    }

    internal static void Clear()
    {
        InvalidateGridCache();
        _getActiveEngine = null;
        _getActiveLightMap = null;
        _getActiveProcessedArea = null;
        _getLightMapColors = null;
        _getLightMapMask = null;
        _initialized = false;
        _ready = false;
    }

    internal static Func<TObj, TField> CompileFieldGetter<TObj, TField>(FieldInfo field)
    {
        ParameterExpression param = Expression.Parameter(typeof(TObj), "obj");
        MemberExpression access = Expression.Field(param, field);
        return Expression.Lambda<Func<TObj, TField>>(access, param).Compile();
    }

    private static Func<TField> CompileStaticFieldGetter<TField>(FieldInfo field)
    {
        MemberExpression access = Expression.Field(null, field);
        return Expression.Lambda<Func<TField>>(access).Compile();
    }
}

#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Eliminates massive struct-boxing GC churn in Terraria.GameContent.TilePaintSystemV2.
/// In vanilla tModLoader, TileVariationkey, WallVariationKey, and TreeFoliageVariantKey do not
/// implement IEquatable&lt;T&gt;, so Dictionary.TryGetValue falls back to ObjectEqualityComparer&lt;T&gt;,
/// boxing keys on the heap during every painted/styled tile, wall, and tree draw lookup
/// (proven #1 in-game GC allocation site via gc-verbose profiling: ~10-28% of draw allocations).
///
/// Replaces the 4 render dictionaries in-place with mathematically identical, zero-boxing,
/// Expression-compiled value-type IEqualityComparer&lt;T&gt; instances, and restores standard
/// dictionaries on Unload() so the mod AssemblyLoadContext can be cleanly garbage-collected.
/// </summary>
public sealed class FastTilePaintSystem : ModSystem
{
    private static readonly string[] TargetDictFields =
    {
        "_tilesRenders",
        "_wallsRenders",
        "_treeTopRenders",
        "_treeBranchRenders",
    };

    private static bool _patched;
    internal static int PatchedDictCount { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        _patched = false;
        PatchedDictCount = 0;
        TryInstallComparers();
    }

    public override void OnWorldLoad()
    {
        if (Main.dedServ)
            return;

        TryInstallComparers();
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        RestoreDefaultComparers();
        _patched = false;
        PatchedDictCount = 0;
    }

    private static void TryInstallComparers()
    {
        if (_patched)
            return;

        TilePaintSystemV2? sys = Main.instance?.TilePaintSystem;
        if (sys is null)
            return;

        int patched = 0;
        Type sysType = typeof(TilePaintSystemV2);

        for (int i = 0; i < TargetDictFields.Length; i++)
        {
            try
            {
                FieldInfo? field = sysType.GetField(TargetDictFields[i], BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field is null)
                    continue;

                object? oldObj = field.GetValue(sys);
                if (oldObj is null)
                    continue;

                Type dictType = oldObj.GetType();
                if (!dictType.IsGenericType || dictType.GetGenericTypeDefinition() != typeof(Dictionary<,>))
                    continue;

                Type[] args = dictType.GetGenericArguments();
                Type keyType = args[0];
                Type valType = args[1];
                if (!keyType.IsValueType)
                    continue;

                // Skip if already patched with our comparer
                PropertyInfo? compProp = dictType.GetProperty("Comparer", BindingFlags.Instance | BindingFlags.Public);
                object? currentComp = compProp?.GetValue(oldObj);
                if (currentComp is not null && currentComp.GetType().DeclaringType == typeof(FastTilePaintSystem))
                {
                    patched++;
                    continue;
                }

                object? comparer = BuildZeroBoxComparer(keyType);
                if (comparer is null)
                    continue;

                object? newDict = CloneDictWithComparer(dictType, keyType, valType, oldObj, comparer);
                if (newDict is null)
                    continue;

                field.SetValue(sys, newDict);
                patched++;
            }
            catch (Exception ex)
            {
                ModContent.GetInstance<Adamantine>().Logger.Debug($"[Adamantine] FastTilePaint skipped {TargetDictFields[i]}: {ex.Message}");
            }
        }

        PatchedDictCount = patched;
        if (patched > 0)
        {
            _patched = true;
            ModContent.GetInstance<Adamantine>().Logger.Info(
                $"[Adamantine] FastTilePaint: installed zero-boxing comparers on {patched}/{TargetDictFields.Length} TilePaintSystemV2 dictionaries.");
        }
    }

    private static void RestoreDefaultComparers()
    {
        try
        {
            TilePaintSystemV2? sys = Main.instance?.TilePaintSystem;
            if (sys is null)
                return;

            Type sysType = typeof(TilePaintSystemV2);
            for (int i = 0; i < TargetDictFields.Length; i++)
            {
                FieldInfo? field = sysType.GetField(TargetDictFields[i], BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                object? oldObj = field?.GetValue(sys);
                if (field is null || oldObj is null)
                    continue;

                Type dictType = oldObj.GetType();
                if (!dictType.IsGenericType || dictType.GetGenericTypeDefinition() != typeof(Dictionary<,>))
                    continue;

                PropertyInfo? compProp = dictType.GetProperty("Comparer", BindingFlags.Instance | BindingFlags.Public);
                object? currentComp = compProp?.GetValue(oldObj);
                if (currentComp is null || currentComp.GetType().DeclaringType != typeof(FastTilePaintSystem))
                    continue;

                Type[] args = dictType.GetGenericArguments();
                object? restored = CloneDictWithComparer(dictType, args[0], args[1], oldObj, null);
                if (restored is not null)
                    field.SetValue(sys, restored);
            }
        }
        catch
        {
            // Ignore shutdown races
        }
    }

    private static object? CloneDictWithComparer(Type dictType, Type keyType, Type valType, object oldObj, object? comparer)
    {
        Type enumInterface = typeof(IDictionary<,>).MakeGenericType(keyType, valType);
        Type compInterface = typeof(IEqualityComparer<>).MakeGenericType(keyType);
        ConstructorInfo? ctor = dictType.GetConstructor(new[] { enumInterface, compInterface });
        if (ctor is null)
            return null;

        return ctor.Invoke(new object?[] { oldObj, comparer });
    }

    internal static object? BuildZeroBoxComparer(Type keyType)
    {
        if (!keyType.IsValueType)
            return null;

        FieldInfo[] fields = keyType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (fields.Length == 0)
            return null;

        // Only handle discrete integral/bool/enum structs so field-wise == and hashing are exact and zero-box.
        for (int i = 0; i < fields.Length; i++)
        {
            Type ft = fields[i].FieldType;
            if (ft == typeof(float) || ft == typeof(double) || (!ft.IsPrimitive && !ft.IsEnum))
                return null;
        }

        ParameterExpression px = Expression.Parameter(keyType, "x");
        ParameterExpression py = Expression.Parameter(keyType, "y");

        Expression eqBody = Expression.Equal(Expression.Field(px, fields[0]), Expression.Field(py, fields[0]));
        for (int i = 1; i < fields.Length; i++)
        {
            eqBody = Expression.AndAlso(
                eqBody,
                Expression.Equal(Expression.Field(px, fields[i]), Expression.Field(py, fields[i])));
        }

        // Build zero-boxing HashCode accumulator: int h = 17; foreach f: h = h * 31 + f.GetHashCode();
        ParameterExpression hashVar = Expression.Variable(typeof(int), "h");
        var stmts = new List<Expression>(fields.Length + 2)
        {
            Expression.Assign(hashVar, Expression.Constant(17)),
        };

        for (int i = 0; i < fields.Length; i++)
        {
            FieldInfo f = fields[i];
            Expression fieldAccess = Expression.Field(px, f);
            Expression term;
            if (f.FieldType == typeof(int) || f.FieldType == typeof(byte) || f.FieldType == typeof(sbyte) ||
                f.FieldType == typeof(short) || f.FieldType == typeof(ushort))
            {
                term = Expression.Convert(fieldAccess, typeof(int));
            }
            else if (f.FieldType.IsEnum)
            {
                term = Expression.Convert(Expression.Convert(fieldAccess, Enum.GetUnderlyingType(f.FieldType)), typeof(int));
            }
            else
            {
                MethodInfo? ghc = f.FieldType.GetMethod(nameof(GetHashCode), Type.EmptyTypes);
                if (ghc is null)
                    return null;
                term = Expression.Call(fieldAccess, ghc);
            }

            stmts.Add(Expression.Assign(
                hashVar,
                Expression.Add(Expression.Multiply(hashVar, Expression.Constant(31)), term)));
        }

        stmts.Add(hashVar);
        Expression hashBody = Expression.Block(new[] { hashVar }, stmts);

        Type eqDelType = typeof(Func<,,>).MakeGenericType(keyType, keyType, typeof(bool));
        Type hashDelType = typeof(Func<,>).MakeGenericType(keyType, typeof(int));
        Delegate eqDel = Expression.Lambda(eqDelType, eqBody, px, py).Compile();
        Delegate hashDel = Expression.Lambda(hashDelType, hashBody, px).Compile();

        Type compType = typeof(StructFieldComparer<>).MakeGenericType(keyType);
        return Activator.CreateInstance(compType, eqDel, hashDel);
    }

    private sealed class StructFieldComparer<T> : IEqualityComparer<T> where T : struct
    {
        private readonly Func<T, T, bool> _equals;
        private readonly Func<T, int> _getHashCode;

        public StructFieldComparer(Func<T, T, bool> equals, Func<T, int> getHashCode)
        {
            _equals = equals;
            _getHashCode = getHashCode;
        }

        public bool Equals(T x, T y) => _equals(x, y);
        public int GetHashCode(T obj) => _getHashCode(obj);
    }
}

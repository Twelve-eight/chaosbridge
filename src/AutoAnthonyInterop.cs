using System.Collections.Concurrent;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace ChaosBridge;

/// <summary>
/// Reflection gateway to the AutoAnthony assembly. ChaosBridge is a SOFT dependency
/// (ChaosBridge.json declares only BaseLib): the published DLL's CLI metadata
/// AssemblyRef table must NEVER name AutoAnthony, or a user without AutoAnthony hits a
/// TypeLoadException the moment the JIT touches a method that hard-references an AA
/// type. Every AutoAnthony type/enum/property is therefore resolved through this
/// gateway at runtime instead of a compile-time typed reference.
///
/// All members are null-safe when AutoAnthony is absent: callers only reach the AA
/// paths after Bootstrap's present-probe (AppDomain scan) has fired, but the gateway
/// still degrades to null / false / pass-through rather than throwing if a symbol
/// cannot be resolved (AA version drift).
/// </summary>
internal static class AutoAnthonyInterop
{
    internal const string AssemblyName = "AutoAnthony";

    private static readonly ConcurrentDictionary<string, Type?> TypeCache = new(StringComparer.Ordinal);

    private static Type? _generatedCharacterType;
    private static object? _ironcladBoxed;
    private static PropertyInfo? _isRunActiveProp;
    private static bool _isRunActiveResolved;
    private static MethodInfo? _cardPoolOpenGeneric;
    private static bool _cardPoolResolved;

    /// <summary>Resolve a type from the loaded AutoAnthony assembly. Returns null when
    /// AutoAnthony is not loaded or the type name drifted.</summary>
    internal static Type? ResolveType(string fullName)
    {
        return TypeCache.GetOrAdd(fullName, static name =>
        {
            Type? t = Type.GetType(name + ", " + AssemblyName);
            if (t != null)
            {
                return t;
            }
            Assembly? asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == AssemblyName);
            return asm?.GetType(name);
        });
    }

    /// <summary>ChaosCardGenerator.GeneratedCharacter enum type (or null when absent).</summary>
    internal static Type? GeneratedCharacterType =>
        _generatedCharacterType ??= ResolveType("ChaosCardGenerator.GeneratedCharacter");

    /// <summary>Boxed GeneratedCharacter.Ironclad (underlying value 0), the universal
    /// activation carrier. Null when AutoAnthony is absent.</summary>
    internal static object? IroncladGenChar
    {
        get
        {
            Type? t = GeneratedCharacterType;
            if (t == null)
            {
                return null;
            }
            return _ironcladBoxed ??= Enum.ToObject(t, 0);
        }
    }

    /// <summary>AutoAnthony.ChaosRunDefinitions.IsRunActive. False when absent — a
    /// non-Native pool getter then passes through to the character's own pool.</summary>
    internal static bool IsRunActive
    {
        get
        {
            if (!_isRunActiveResolved)
            {
                _isRunActiveResolved = true;
                _isRunActiveProp = ResolveType("AutoAnthony.ChaosRunDefinitions")?
                    .GetProperty("IsRunActive", BindingFlags.Public | BindingFlags.Static);
            }
            object? value = _isRunActiveProp?.GetValue(null);
            return value is bool b && b;
        }
    }

    /// <summary>Reflective ModelDb.CardPool&lt;T&gt;() for an AutoAnthony pool type
    /// (ChaosIroncladCardPool etc). Null when the pool type/method cannot be resolved.</summary>
    internal static CardPoolModel? CardPool(Type poolType)
    {
        if (!_cardPoolResolved)
        {
            _cardPoolResolved = true;
            _cardPoolOpenGeneric = typeof(ModelDb)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == nameof(ModelDb.CardPool)
                    && m.IsGenericMethodDefinition
                    && m.GetParameters().Length == 0);
        }
        if (_cardPoolOpenGeneric == null)
        {
            return null;
        }
        try
        {
            return _cardPoolOpenGeneric.MakeGenericMethod(poolType).Invoke(null, null) as CardPoolModel;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: reflective ModelDb.CardPool<{poolType.Name}>() failed: {e.Message}");
            return null;
        }
    }

    /// <summary>Resolve the AutoAnthony shared pool type for a redirect PoolMode
    /// (never called for Native/Off/Colorless — Colorless uses the engine pool).</summary>
    internal static Type? ChaosPoolType(PoolMode mode) => mode switch
    {
        PoolMode.Ironclad => ResolveType("AutoAnthony.ChaosIroncladCardPool"),
        PoolMode.Silent => ResolveType("AutoAnthony.ChaosSilentCardPool"),
        PoolMode.Defect => ResolveType("AutoAnthony.ChaosDefectCardPool"),
        PoolMode.Necrobinder => ResolveType("AutoAnthony.ChaosNecrobinderCardPool"),
        PoolMode.Regent => ResolveType("AutoAnthony.ChaosRegentCardPool"),
        _ => null,
    };
}

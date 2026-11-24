using System.Collections.Concurrent;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace ChaosBridge;

/// <summary>
/// Reflection gateway to the AutoAnthony assembly. ChaosBridge is a SOFT dependency:
/// the published DLL must not carry an AutoAnthony AssemblyRef. All AutoAnthony types,
/// enums, properties and methods are therefore resolved here at runtime.
/// </summary>
internal static class AutoAnthonyInterop
{
    internal const string AssemblyName = "AutoAnthony";

    // Only successful resolutions are stored: ConcurrentDictionary never accepts a
    // null value, and an unresolved name must stay retryable for the callers'
    // fail-closed null branches.
    private static readonly ConcurrentDictionary<string, Type> TypeCache = new(StringComparer.Ordinal);

    private static Type? _generatedCharacterType;
    private static object? _ironcladBoxed;
    private static bool _ironcladErrorLogged;
    private static bool _ironcladNameMissWarned;
    private static PropertyInfo? _isRunActiveProp;
    private static bool _isRunActiveResolved;
    private static bool _runActiveErrorLogged;
    private static MethodInfo? _cardPoolOpenGeneric;
    private static bool _cardPoolResolved;
    private static bool _cardPoolLookupErrorLogged;

    /// <summary>True only while the optional AutoAnthony assembly is loaded; false on any reflection failure.</summary>
    internal static bool IsLoaded
    {
        get
        {
            try
            {
                return AppDomain.CurrentDomain.GetAssemblies()
                    .Any(a => string.Equals(a.GetName().Name, AssemblyName, StringComparison.Ordinal));
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Clear only the cached optional-assembly members after AutoAnthony is loaded.
    /// This closes the late-load window without changing the soft dependency contract.
    /// </summary>
    internal static void InvalidateCaches()
    {
        TypeCache.Clear();
        _generatedCharacterType = null;
        _ironcladBoxed = null;
        _ironcladErrorLogged = false;
        _ironcladNameMissWarned = false;
        _isRunActiveProp = null;
        _isRunActiveResolved = false;
        _runActiveErrorLogged = false;
        _cardPoolLookupErrorLogged = false;
    }

    /// <summary>
    /// Resolve a type from the loaded AutoAnthony assembly. Null is fail closed.
    /// Failures (missing assembly, type drift, reflection exception) are not cached,
    /// so the callers' null branches stay retryable.
    /// </summary>
    internal static Type? ResolveType(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
        {
            return null;
        }
        if (TypeCache.TryGetValue(fullName, out Type? cached))
        {
            return cached;
        }

        Type? resolved = ResolveTypeUncached(fullName);
        if (resolved != null)
        {
            // Only a non-null Type is ever written; a null value must never enter
            // ConcurrentDictionary (it would throw and defeat fail-closed handling).
            TypeCache.TryAdd(fullName, resolved);
        }
        return resolved;
    }

    private static Type? ResolveTypeUncached(string fullName)
    {
        try
        {
            Type? t = Type.GetType(fullName + ", " + AssemblyName, throwOnError: false);
            if (t != null)
            {
                return t;
            }
            Assembly? asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, AssemblyName, StringComparison.Ordinal));
            return asm?.GetType(fullName, throwOnError: false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ChaosCardGenerator.GeneratedCharacter enum type, or null when absent.</summary>
    internal static Type? GeneratedCharacterType =>
        _generatedCharacterType ??= ResolveType("ChaosCardGenerator.GeneratedCharacter");

    /// <summary>Boxed GeneratedCharacter.Ironclad, or null when absent.</summary>
    internal static object? IroncladGenChar
    {
        get
        {
            if (_ironcladBoxed != null)
            {
                return _ironcladBoxed;
            }
            try
            {
                Type? t = GeneratedCharacterType;
                if (t == null || !t.IsEnum)
                {
                    return null;
                }
                // Resolve by NAME, not by numeric value. AA's GeneratedCharacter ordering
                // is not a contract this mod can observe; a renumbering would silently
                // rotate the activation carrier of every bridged character (and with it
                // the pool AA generates and the save snapshot identity). The numeric
                // fallback is only reached when AA has no such member at all, and it is
                // logged.
                if (Enum.TryParse(t, "Ironclad", ignoreCase: false, out object? byName)
                    && byName != null
                    && Enum.IsDefined(t, byName))
                {
                    return _ironcladBoxed = byName;
                }
                if (!_ironcladNameMissWarned)
                {
                    _ironcladNameMissWarned = true;
                    Bootstrap.Log.Error($"ChaosBridge: AutoAnthony {t.FullName} has no 'Ironclad' member; falling back to numeric value 0 as the activation carrier.");
                }
                object boxed = Enum.ToObject(t, 0);
                if (!Enum.IsDefined(t, boxed))
                {
                    Bootstrap.Log.Error($"ChaosBridge: AutoAnthony {t.FullName} has no defined value 0 either; the character bridge has no carrier and stays inactive.");
                    return null;
                }
                return _ironcladBoxed = boxed;
            }
            catch (Exception e)
            {
                if (!_ironcladErrorLogged)
                {
                    _ironcladErrorLogged = true;
                    Bootstrap.Log.Error($"ChaosBridge: AutoAnthony GeneratedCharacter.Ironclad reflection failed; optional character bridge is inactive: {e.Message}");
                }
                return null;
            }
        }
    }

    /// <summary>
    /// Raw AutoAnthony run state. This is the only property used by the transform gate;
    /// it is not suppressed by the character-bridge setting. False is returned when the
    /// optional assembly, property, or reflection call is unavailable.
    /// </summary>
    internal static bool RawIsRunActive
    {
        get
        {
            bool active = false;
            try
            {
                if (!IsLoaded)
                {
                    ChaosBridgeConfig.ObserveRunState(false);
                    return false;
                }
                if (!_isRunActiveResolved)
                {
                    // Latch only after a successful lookup: a missing/renamed property
                    // or a transient reflection failure stays retryable while the
                    // optional gate remains inactive (fail closed).
                    PropertyInfo? resolved = ResolveType("AutoAnthony.ChaosRunDefinitions")?
                        .GetProperty("IsRunActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (resolved != null)
                    {
                        _isRunActiveProp = resolved;
                        _isRunActiveResolved = true;
                    }
                }
                object? value = _isRunActiveProp?.GetValue(null);
                active = value is bool b && b;
                if (_isRunActiveProp == null && !_runActiveErrorLogged)
                {
                    _runActiveErrorLogged = true;
                    Bootstrap.Log.Error("ChaosBridge: AutoAnthony ChaosRunDefinitions.IsRunActive was not found; optional run gate is inactive.");
                }
            }
            catch (Exception e)
            {
                if (!_runActiveErrorLogged)
                {
                    _runActiveErrorLogged = true;
                    Bootstrap.Log.Error($"ChaosBridge: AutoAnthony IsRunActive reflection failed; optional run gate is inactive: {e.Message}");
                }
            }
            ChaosBridgeConfig.ObserveRunState(active);
            return active;
        }
    }

    /// <summary>
    /// Effective gate for the D02 pool redirect prefixes. A pool redirect is allowed
    /// only while AutoAnthony is active and the latched character group is enabled.
    /// </summary>
    internal static bool IsRunActive =>
        RawIsRunActive && ChaosBridgeConfig.IsCharacterBridgeEnabledForCurrentRun;

    /// <summary>Reflective ModelDb.CardPool&lt;T&gt; for an AutoAnthony pool type.</summary>
    internal static CardPoolModel? CardPool(Type poolType)
    {
        if (!_cardPoolResolved)
        {
            try
            {
                // Reflection enumeration order is unspecified, so never take "the first
                // match": accept the target only when exactly one overload matches.
                List<MethodInfo> candidates = typeof(ModelDb)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == nameof(ModelDb.CardPool)
                        && m.IsGenericMethodDefinition
                        && m.GetParameters().Length == 0)
                    .ToList();
                // The reflection enumeration succeeded; a missing or ambiguous method is
                // stable for this process, while an exception below stays retryable.
                _cardPoolResolved = true;
                _cardPoolOpenGeneric = candidates.Count == 1 ? candidates[0] : null;
                if (candidates.Count == 0)
                {
                    Bootstrap.Log.Error("ChaosBridge: ModelDb.CardPool<T> generic method was not found; optional pool redirect is inactive.");
                }
                else if (candidates.Count > 1)
                {
                    Bootstrap.Log.Error($"ChaosBridge: ModelDb.CardPool<T> is ambiguous ({candidates.Count} zero-parameter generic overloads); refusing to guess, optional pool redirect is inactive.");
                }
            }
            catch (Exception e)
            {
                if (!_cardPoolLookupErrorLogged)
                {
                    _cardPoolLookupErrorLogged = true;
                    Bootstrap.Log.Error($"ChaosBridge: ModelDb.CardPool<T> lookup failed; optional pool redirect is inactive: {e.Message}");
                }
            }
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

    /// <summary>Resolve the AutoAnthony shared pool type for a redirect PoolMode.</summary>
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
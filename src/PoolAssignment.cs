using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

namespace ChaosBridge;

/// <summary>
/// Getter prefixes for non-Native pool identities (DEVELOP.md section 3): during
/// chaos runs the character's CardPool getter resolves to the configured shared pool.
/// NATIVE characters never reach PatchGetter - their pool identity is their own
/// registered pool, untouched.
///
/// Reflection cutover (2026-09-23): Colorless redirect uses the ENGINE
/// ColorlessCardPool. The Ironclad/Silent/Defect/Necrobinder/Regent redirects target
/// AutoAnthony's Chaos*CardPool types, resolved reflectively via
/// <see cref="AutoAnthonyInterop"/> so this assembly carries no compile-time
/// AutoAnthony reference.
///
/// Mount state contract (D02): every call returns ChaosBridgePatchStatus so the
/// caller can distinguish "mounted" from "clean skip" and "failed mount"; Applied is
/// only reported after a positive GetPatchInfo verification of our exact prefix method and owner id.
/// RedirectPoolTypes is an append-only side table (one entry per patched getter).
/// </summary>
internal static class PoolAssignment
{
    // getter MethodInfo -> concrete pool type this feature redirects it to. Populated
    // at patch time on the main mod-init/scan thread; read inside the getter prefix.
    // ConcurrentDictionary keeps the read side safe against a late assembly-load
    // retry adding more entries. Entries are removed again only by UnpatchGetter when
    // a later run's latched config no longer wants this redirect.
    private static readonly ConcurrentDictionary<MethodBase, Type> RedirectPoolTypes = new();

    /// <summary>Apply a getter redirect. Returns Applied only after positive
    /// verification; Partial when a failed mount could not be cleaned up.</summary>
    internal static ChaosBridgePatchStatus PatchGetter(Harmony harmony, MethodInfo getter, PoolMode mode)
    {
        if (harmony == null || getter == null)
        {
            return ChaosBridgePatchStatus.Failed;
        }

        // Colorless targets the engine pool (no reflection). The other redirect modes
        // target AutoAnthony pool types - resolve them now so an unresolved type is a
        // clean fail (retryable) rather than a runtime failure inside the prefix.
        Type? aaPoolType = null;
        string prefixName;
        switch (mode)
        {
            case PoolMode.Colorless:
                prefixName = nameof(ReplaceColorless);
                break;
            case PoolMode.Ironclad:
            case PoolMode.Silent:
            case PoolMode.Defect:
            case PoolMode.Necrobinder:
            case PoolMode.Regent:
                aaPoolType = AutoAnthonyInterop.ChaosPoolType(mode);
                if (aaPoolType == null)
                {
                    Bootstrap.Log.Error($"ChaosBridge: pool mode {mode} needs AutoAnthony's Chaos{mode}CardPool but it could not be resolved - skipped, will retry.");
                    return ChaosBridgePatchStatus.Failed;
                }
                prefixName = nameof(ReplaceChaosPool);
                break;
            default:
                return ChaosBridgePatchStatus.Failed; // Native/Off must never be patched
        }

        MethodInfo? prefixMethod = null;
        try
        {
            prefixMethod = AccessTools.Method(typeof(PoolAssignment), prefixName);
            if (prefixMethod == null)
            {
                Bootstrap.Log.Error($"ChaosBridge: pool getter prefix {prefixName} was not found - skipped, will retry.");
                return ChaosBridgePatchStatus.Failed;
            }

            if (!IsMounted(harmony, getter, prefixMethod))
            {
                // State protection: a getter must never carry two of this feature's
                // redirect prefixes at once. If a different owned prefix is already
                // mounted, the caller's transaction is out of sync - fail closed and
                // let the registry's native-capture phase remove it first.
                if (HasOwnedRedirect(getter))
                {
                    Bootstrap.Log.Error($"ChaosBridge: pool getter {getter.DeclaringType?.Name} already carries a different owned redirect; refusing to stack (fail closed).");
                    return ChaosBridgePatchStatus.Failed;
                }
                HarmonyMethod prefix = new(prefixMethod);
                harmony.Patch(getter, prefix: prefix);
            }

            if (!IsMounted(harmony, getter, prefixMethod))
            {
                Bootstrap.Log.Error($"ChaosBridge: pool getter patch for {getter.DeclaringType?.Name} was not verified - removing leftovers, will retry.");
                bool clean = UnpatchAllOwned(harmony, getter);
                return clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial;
            }
            // Side table is written ONLY after the mount is positively verified, so a
            // failed/rolled-back mount can never leave a stale redirect type behind.
            // Colorless targets the engine pool and the AA modes target Chaos* pools;
            // both are recorded so UnpatchGetter can remove a stale redirect when the
            // next run's latched config changes the mode.
            Type redirectType = aaPoolType ?? typeof(ColorlessCardPool);
            RedirectPoolTypes[getter] = redirectType;
            return ChaosBridgePatchStatus.Applied;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter patch failed ({mode}): {e.Message}");
            bool clean = UnpatchAllOwned(harmony, getter);
            return clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial;
        }
    }

    /// <summary>Positive verification that our exact prefix method is present on the getter.</summary>
    private static bool IsMounted(Harmony harmony, MethodInfo getter, MethodInfo prefix)
    {
        try
        {
            Patches? info = Harmony.GetPatchInfo(getter);
            return info != null && info.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == prefix);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Remove our exact prefix from the getter; true when it is gone.</summary>
    private static bool TryUnpatch(Harmony harmony, MethodInfo getter, MethodInfo prefix)
    {
        try
        {
            Patches? before = Harmony.GetPatchInfo(getter);
            if (before == null || !before.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == prefix))
            {
                return true; // nothing of ours on this getter
            }
            harmony.Unpatch(getter, prefix);
            Patches? after = Harmony.GetPatchInfo(getter);
            return after == null || !after.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == prefix);
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter cleanup failed for {getter.DeclaringType?.Name}: {e.Message}");
            return false;
        }
    }


    /// <summary>
    /// Remove the exact (getter, prefix) pair this feature mounted when a later run's
    /// latched configuration no longer wants a redirect on that character. Returns
    /// true when no owned entry remains. Foreign patches are never touched: the
    /// unpatch and the follow-up verification both key on this feature's exact prefix
    /// MethodInfo plus the Harmony owner id.
    /// </summary>
    internal static bool UnpatchGetter(Harmony harmony, MethodInfo getter, PoolMode mode)
    {
        if (harmony == null || getter == null)
        {
            return false;
        }
        string prefixName = mode switch
        {
            PoolMode.Colorless => nameof(ReplaceColorless),
            PoolMode.Ironclad or PoolMode.Silent or PoolMode.Defect or PoolMode.Necrobinder or PoolMode.Regent => nameof(ReplaceChaosPool),
            _ => string.Empty,
        };
        if (prefixName.Length == 0)
        {
            return false;
        }
        try
        {
            MethodInfo? prefixMethod = AccessTools.Method(typeof(PoolAssignment), prefixName);
            if (prefixMethod == null)
            {
                // The prefix method cannot be resolved, so this process cannot have
                // mounted it either; nothing of ours can be present.
                RedirectPoolTypes.TryRemove(getter, out _);
                return true;
            }
            bool clean = TryUnpatch(harmony, getter, prefixMethod) && !HasOwnedRedirect(getter);
            if (clean)
            {
                RedirectPoolTypes.TryRemove(getter, out _);
            }
            return clean;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter unpatch failed for {getter.DeclaringType?.Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>True when either owned redirect prefix is present on the getter.
    /// A Harmony query failure is reported and treated as occupied (fail closed), so
    /// callers never mount a second owned prefix on top of an unknown state.</summary>
    internal static bool HasOwnedRedirect(MethodInfo getter)
    {
        if (getter == null)
        {
            return false;
        }
        try
        {
            Patches? info = Harmony.GetPatchInfo(getter);
            if (info == null)
            {
                return false;
            }
            MethodInfo? colorless = AccessTools.Method(typeof(PoolAssignment), nameof(ReplaceColorless));
            MethodInfo? chaos = AccessTools.Method(typeof(PoolAssignment), nameof(ReplaceChaosPool));
            return info.Prefixes.Any(p => p.owner == Bootstrap.ModId
                && ((colorless != null && p.PatchMethod == colorless)
                    || (chaos != null && p.PatchMethod == chaos)));
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: owned-redirect probe failed for {getter.DeclaringType?.Name}: {e.Message}; treating the getter as occupied (fail closed).");
            return true;
        }
    }

    /// <summary>Positive check that this exact mode's owned prefix method is mounted.
    /// A Harmony query failure is reported and reported as not-mounted; the caller's
    /// mount path additionally refuses to stack when <see cref="HasOwnedRedirect"/>
    /// cannot prove the getter is clean.</summary>
    internal static bool IsOwnedPrefixMounted(MethodInfo getter, PoolMode mode)
    {
        if (getter == null)
        {
            return false;
        }
        string prefixName = mode switch
        {
            PoolMode.Colorless => nameof(ReplaceColorless),
            PoolMode.Ironclad or PoolMode.Silent or PoolMode.Defect or PoolMode.Necrobinder or PoolMode.Regent => nameof(ReplaceChaosPool),
            _ => string.Empty,
        };
        if (prefixName.Length == 0)
        {
            return false;
        }
        try
        {
            MethodInfo? prefixMethod = AccessTools.Method(typeof(PoolAssignment), prefixName);
            if (prefixMethod == null)
            {
                return false;
            }
            Patches? info = Harmony.GetPatchInfo(getter);
            return info != null && info.Prefixes.Any(p => p.owner == Bootstrap.ModId && p.PatchMethod == prefixMethod);
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: owned-prefix probe failed for {getter.DeclaringType?.Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Remove BOTH owned redirect prefixes from the getter and verify no owned entry
    /// remains; clears the side table only after that verification. Used by the
    /// registry's rollback/native-capture phases so a partially applied or mistaken
    /// mode can never leave a residual prefix that misrepresents the native pool.
    /// Foreign patches are never touched.
    /// </summary>
    internal static bool UnpatchAllOwned(Harmony harmony, MethodInfo getter)
    {
        if (harmony == null || getter == null)
        {
            return false;
        }
        try
        {
            MethodInfo? colorless = AccessTools.Method(typeof(PoolAssignment), nameof(ReplaceColorless));
            MethodInfo? chaos = AccessTools.Method(typeof(PoolAssignment), nameof(ReplaceChaosPool));
            bool clean = true;
            if (colorless != null && !TryUnpatch(harmony, getter, colorless))
            {
                clean = false;
            }
            if (chaos != null && !TryUnpatch(harmony, getter, chaos))
            {
                clean = false;
            }
            if (!clean || HasOwnedRedirect(getter))
            {
                return false;
            }
            RedirectPoolTypes.TryRemove(getter, out _);
            return true;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: full owned-prefix cleanup failed for {getter.DeclaringType?.Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>Side-table lookup for the redirect target of a getter. Returns false
    /// when the process never recorded a target (for example the Colorless prefix,
    /// which is behavior-complete without a table entry).</summary>
    internal static bool TryGetRedirectTarget(MethodInfo getter, out Type? target)
    {
        target = null;
        if (getter == null)
        {
            return false;
        }
        return RedirectPoolTypes.TryGetValue(getter, out target);
    }

    /// <summary>Verify that the mounted prefix is this feature's exact mode prefix and
    /// that the side table names the pool type that mode resolves to. Any mismatch or
    /// reflection/Harmony failure is false (the caller must treat the state as drifted
    /// and fail closed).</summary>
    internal static bool MatchesRedirectTarget(MethodInfo getter, PoolMode mode)
    {
        try
        {
            if (!IsOwnedPrefixMounted(getter, mode))
            {
                return false;
            }
            Type? expected = mode switch
            {
                PoolMode.Colorless => typeof(ColorlessCardPool),
                PoolMode.Ironclad or PoolMode.Silent or PoolMode.Defect or PoolMode.Necrobinder or PoolMode.Regent
                    => AutoAnthonyInterop.ChaosPoolType(mode),
                _ => null,
            };
            if (expected == null)
            {
                return false;
            }
            return RedirectPoolTypes.TryGetValue(getter, out Type? actual) && actual == expected;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: redirect-target verification failed for {getter.DeclaringType?.Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>True when any patch owner other than this Harmony instance is present
    /// on the getter. Probe failure is reported to the caller (out probeFailed) so the
    /// registry can fail closed instead of assuming a foreign owner is absent.</summary>
    internal static bool HasForeignOwner(MethodInfo getter, out bool probeFailed)
    {
        probeFailed = false;
        if (getter == null)
        {
            return false;
        }
        try
        {
            Patches? info = Harmony.GetPatchInfo(getter);
            return info != null && info.Owners.Any(owner => !string.Equals(owner, Bootstrap.ModId, StringComparison.Ordinal));
        }
        catch (Exception e)
        {
            probeFailed = true;
            Bootstrap.Log.Error($"ChaosBridge: foreign-owner probe failed for {getter.DeclaringType?.Name}: {e.Message}; treating the getter as unsafe (fail closed).");
            return false;
        }
    }

    // Single gate: AutoAnthony.ChaosRunDefinitions.IsRunActive (read reflectively) -
    // identical to v0.1 PoolPrefix and to AA's own pool patches; outside chaos runs
    // every getter passes through untouched.
    private static bool ReplaceColorless(CharacterModel? __instance, ref CardPoolModel __result, MethodBase __originalMethod)
    {
        // Behavioral gate = committed registry state, not the mere presence of a
        // Harmony entry. If the registry does not claim this exact getter with the
        // Colorless mode for THIS character instance, a residual prefix passes through
        // to the native pool. The instance decides because one CardPool getter
        // MethodInfo can be shared by several characters.
        if (!AutoAnthonyInterop.IsRunActive
            || !Registry.IsRedirectActiveFor(__originalMethod, __instance?.GetType(), PoolMode.Colorless))
        {
            return true;
        }
        __result = ModelDb.CardPool<ColorlessCardPool>();
        return false;
    }

    // Shared prefix for every AutoAnthony Chaos*CardPool redirect. __originalMethod is
    // the patched getter; its resolved AA pool type comes from RedirectPoolTypes, and the
    // pool instance is fetched via reflective ModelDb.CardPool<T>() (MakeGenericMethod).
    private static bool ReplaceChaosPool(CharacterModel? __instance, ref CardPoolModel __result, MethodBase __originalMethod)
    {
        // Behavioral gate = committed registry mode for this exact getter AND character
        // instance. Mode and target type are derived from the same committed entry, so a
        // residual Chaos prefix belonging to a previous mode can never redirect the new
        // pool, and a character sharing the getter keeps its own identity.
        if (!AutoAnthonyInterop.IsRunActive
            || !Registry.TryGetCommittedRedirectMode(__originalMethod, __instance?.GetType(), out PoolMode mode))
        {
            return true;
        }
        Type? poolType = AutoAnthonyInterop.ChaosPoolType(mode);
        if (poolType == null)
        {
            return true; // not a Chaos mode / AA type unresolved - fall through
        }
        CardPoolModel? pool = AutoAnthonyInterop.CardPool(poolType);
        if (pool == null)
        {
            return true; // could not build AA pool - fall through rather than crash
        }
        __result = pool;
        return false;
    }
}

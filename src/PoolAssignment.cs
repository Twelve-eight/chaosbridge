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
    // getter MethodInfo -> resolved AutoAnthony pool type. Populated at patch time on the
    // main mod-init/scan thread; read inside the getter prefix. ConcurrentDictionary keeps
    // the read side safe against a late assembly-load retry adding more entries.
    // Append-only by contract: entries are never removed, so a retry can only add.
    private static readonly ConcurrentDictionary<MethodBase, Type> RedirectPoolTypes = new();

    internal static int MountedRedirectCount => RedirectPoolTypes.Count;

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
                HarmonyMethod prefix = new(prefixMethod);
                harmony.Patch(getter, prefix: prefix);
            }

            if (!IsMounted(harmony, getter, prefixMethod))
            {
                Bootstrap.Log.Error($"ChaosBridge: pool getter patch for {getter.DeclaringType?.Name} was not verified - removing leftovers, will retry.");
                bool clean = prefixMethod == null || TryUnpatch(harmony, getter, prefixMethod);
                return clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial;
            }
            // Side table is written ONLY after the mount is positively verified, so a
            // failed/rolled-back mount can never leave a stale redirect type behind.
            // For the AA-pool redirects, thread the resolved pool type into the prefix
            // as a Harmony state field via a per-getter closure is not possible, so we
            // key the pool type off the patched getter in a side table.
            if (aaPoolType != null)
            {
                RedirectPoolTypes[getter] = aaPoolType;
            }
            return ChaosBridgePatchStatus.Applied;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter patch failed ({mode}): {e.Message}");
            bool clean = prefixMethod == null || TryUnpatch(harmony, getter, prefixMethod);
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


    // Single gate: AutoAnthony.ChaosRunDefinitions.IsRunActive (read reflectively) -
    // identical to v0.1 PoolPrefix and to AA's own pool patches; outside chaos runs
    // every getter passes through untouched.
    private static bool ReplaceColorless(ref CardPoolModel __result)
    {
        if (!AutoAnthonyInterop.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ColorlessCardPool>();
        return false;
    }

    // Shared prefix for every AutoAnthony Chaos*CardPool redirect. __originalMethod is
    // the patched getter; its resolved AA pool type comes from RedirectPoolTypes, and the
    // pool instance is fetched via reflective ModelDb.CardPool<T>() (MakeGenericMethod).
    private static bool ReplaceChaosPool(ref CardPoolModel __result, MethodBase __originalMethod)
    {
        if (!AutoAnthonyInterop.IsRunActive)
        {
            return true;
        }
        if (!RedirectPoolTypes.TryGetValue(__originalMethod, out Type? poolType))
        {
            return true; // unknown redirect target - fall through to native pool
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

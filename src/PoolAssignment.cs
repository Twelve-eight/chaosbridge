using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

namespace ChaosBridge;

/// <summary>
/// Getter prefixes for non-Native pool identities (DEVELOP.md §3): during chaos runs
/// the character's CardPool getter resolves to the configured shared pool. Mirrors
/// AA's own CharacterPoolPatchRouting.ReplacePool semantics; NATIVE characters never
/// reach PatchGetter — their pool identity is their own registered pool, untouched.
///
/// Reflection cutover (2026-09-23): the Colorless redirect uses the ENGINE
/// ColorlessCardPool (a MegaCrit type, safe to reference). The Ironclad/Silent/Defect/
/// Necrobinder/Regent redirects target AutoAnthony's Chaos*CardPool types, which are
/// resolved reflectively via <see cref="AutoAnthonyInterop"/> so this assembly carries
/// no compile-time AutoAnthony reference. IsRunActive is read reflectively too.
/// </summary>
internal static class PoolAssignment
{
    internal static bool PatchGetter(Harmony harmony, MethodInfo getter, PoolMode mode)
    {
        // Colorless targets the engine pool (no reflection). The other redirect modes
        // target AutoAnthony pool types — resolve them now so an unresolved type is a
        // clean skip rather than a runtime failure inside the prefix.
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
                    Bootstrap.Log.Error($"ChaosBridge: pool mode {mode} needs AutoAnthony's Chaos{mode}CardPool but it could not be resolved — skipped.");
                    return false;
                }
                prefixName = nameof(ReplaceChaosPool);
                break;
            default:
                return false; // Native/Off must never be patched
        }

        try
        {
            HarmonyMethod prefix = new(typeof(PoolAssignment), prefixName);
            // For the AA-pool redirects, thread the resolved pool type into the prefix as
            // a Harmony state field via a per-getter closure is not possible, so we key
            // the pool type off the patched getter's declaring type in a side table.
            if (aaPoolType != null)
            {
                RedirectPoolTypes[getter] = aaPoolType;
            }
            harmony.Patch(getter, prefix: prefix);
            return true;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter patch failed ({mode}): {e.Message}");
            return false;
        }
    }

    // getter MethodInfo -> resolved AutoAnthony pool type. Populated at patch time on the
    // main mod-init/scan thread; read inside the getter prefix. ConcurrentDictionary keeps
    // the read side safe against a late assembly-load retry adding more entries.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<MethodBase, Type> RedirectPoolTypes = new();

    // Single gate: AutoAnthony.ChaosRunDefinitions.IsRunActive (read reflectively) —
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
            return true; // unknown redirect target — fall through to native pool
        }
        CardPoolModel? pool = AutoAnthonyInterop.CardPool(poolType);
        if (pool == null)
        {
            return true; // could not build AA pool — fall through rather than crash
        }
        __result = pool;
        return false;
    }
}

#if CHAOSBRIDGE_AUTOANTHONY
using System.Reflection;
using AutoAnthony;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

namespace ChaosBridge;

/// <summary>
/// Getter prefixes for non-Native pool identities (DEVELOP.md §3): during chaos runs
/// the character's CardPool getter resolves to the configured shared AA pool. Mirrors
/// AA's own CharacterPoolPatchRouting.ReplacePool semantics; NATIVE characters never
/// reach PatchGetter — their pool identity is their own registered pool, untouched.
/// </summary>
internal static class PoolAssignment
{
    internal static bool PatchGetter(Harmony harmony, MethodInfo getter, PoolMode mode)
    {
        string? prefix = mode switch
        {
            PoolMode.Colorless => nameof(ReplaceColorless),
            PoolMode.Ironclad => nameof(ReplaceIronclad),
            PoolMode.Silent => nameof(ReplaceSilent),
            PoolMode.Defect => nameof(ReplaceDefect),
            PoolMode.Necrobinder => nameof(ReplaceNecrobinder),
            PoolMode.Regent => nameof(ReplaceRegent),
            _ => null, // Native/Off must never be patched
        };
        if (prefix == null)
        {
            return false;
        }
        try
        {
            harmony.Patch(getter, prefix: new HarmonyMethod(typeof(PoolAssignment), prefix));
            return true;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool getter patch failed ({mode}): {e.Message}");
            return false;
        }
    }

    // Single gate: ChaosRunDefinitions.IsRunActive — identical to v0.1 PoolPrefix and to
    // AA's own pool patches; outside chaos runs every getter passes through untouched.
    private static bool ReplaceColorless(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ColorlessCardPool>();
        return false;
    }

    private static bool ReplaceIronclad(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ChaosIroncladCardPool>();
        return false;
    }

    private static bool ReplaceSilent(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ChaosSilentCardPool>();
        return false;
    }

    private static bool ReplaceDefect(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ChaosDefectCardPool>();
        return false;
    }

    private static bool ReplaceNecrobinder(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ChaosNecrobinderCardPool>();
        return false;
    }

    private static bool ReplaceRegent(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true;
        }
        __result = ModelDb.CardPool<ChaosRegentCardPool>();
        return false;
    }
}
#endif

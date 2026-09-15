using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

namespace ChaosBridge;

/// <summary>
/// Rule B (DEVELOP.md §4.3): deterministic ModelDb pool ordering.
///
/// CardModel.Pool resolves a card's owning pool first-wins over ModelDb.AllCardPools,
/// which the engine builds as AllCharacterCardPools.Concat(AllSharedCardPools). Custom
/// (modded) character pools therefore race in mod load order: two machines with the
/// same mod list can resolve a duplicate card id to DIFFERENT pools — transform
/// candidates and card frames diverge, MP saves split. This patch stabilizes the
/// sequence into blocks:
///   0 = the five engine character pools (original relative order),
///   1 = every other pool from the character-pool sequence, keyed by ModelId.Entry
///       (ordinal — the only cross-machine-stable handle),
///   2 = the seven engine shared pools (original relative order),
///   3 = anything else (original relative order, after block 2).
/// The sorted sequence is written back into ModelDb's private static cache fields —
/// the getters short-circuit from them once Preload() has materialized, so a pure
/// return-value fix would only apply to the very first read.
///
/// No AutoAnthony dependency and not gated on chaos runs: a universal determinism fix,
/// active in stub builds too. With zero custom pools the engine sequence is already
/// canonical and passes through untouched (vanilla-identical, engine cache untouched).
/// </summary>
internal static class PoolOrder
{
    private static bool _applied;
    private static bool _orderLogEmitted;
    private static readonly HashSet<string> FieldWriteWarned = [];

    // Last sequence instance each postfix already verified/sorted. Both getters cache
    // their return value, so the same instance comes back on every call — the identity
    // check keeps the steady state O(1) (no re-sort, no re-allocation per read).
    private static IEnumerable<CardPoolModel>? _verifiedAllCardPools;
    private static IEnumerable<CardPoolModel>? _verifiedCharacterCardPools;

    internal static void Apply(Harmony harmony)
    {
        if (_applied)
        {
            return; // idempotence latch: patches must never be mounted twice
        }
        _applied = true;

        if (!ChaosBridgeConfig.DeterministicPoolOrder)
        {
            Bootstrap.Log.Info("ChaosBridge: deterministic pool order disabled by config — duplicate-id scan order follows mod load order.");
            return;
        }

        PatchPostfix(harmony, nameof(ModelDb.AllCardPools), nameof(AllCardPoolsPostfix));
        PatchPostfix(harmony, nameof(ModelDb.AllCharacterCardPools), nameof(AllCharacterCardPoolsPostfix));
    }

    private static void PatchPostfix(Harmony harmony, string propertyName, string postfixName)
    {
        try
        {
            MethodInfo? getter = AccessTools.PropertyGetter(typeof(ModelDb), propertyName);
            if (getter == null)
            {
                Bootstrap.Log.Error($"ChaosBridge: ModelDb.{propertyName} getter not found — deterministic order inactive for it.");
                return;
            }
            harmony.Patch(getter, postfix: new HarmonyMethod(typeof(PoolOrder), postfixName));
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: patching ModelDb.{propertyName} failed: {e.Message}");
        }
    }

    // Postfix signatures match the getters' IEnumerable<CardPoolModel> return type exactly.
    private static void AllCardPoolsPostfix(ref IEnumerable<CardPoolModel> __result)
    {
        __result = Reorder(__result, "_allCardPools", ref _verifiedAllCardPools, allPoolsSequence: true);
    }

    private static void AllCharacterCardPoolsPostfix(ref IEnumerable<CardPoolModel> __result)
    {
        __result = Reorder(__result, "_allCharacterCardPools", ref _verifiedCharacterCardPools, allPoolsSequence: false);
    }

    private static IEnumerable<CardPoolModel> Reorder(IEnumerable<CardPoolModel> source, string cacheField,
        ref IEnumerable<CardPoolModel>? verified, bool allPoolsSequence)
    {
        if (ReferenceEquals(source, verified))
        {
            return source; // already canonical (our frozen sorted list, or a pass-through sequence)
        }

        List<CardPoolModel> pools;
        try
        {
            pools = [.. source];
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: pool order pass failed enumerating {cacheField}: {e.Message}");
            return source;
        }

        // Provenance for unclassified pools: in the combined AllCardPools sequence a pool
        // that is neither an engine character pool nor an engine shared pool only counts
        // as a custom character pool (block 1) if it actually came from the
        // character-pool sequence; anything else (e.g. a mod appending to
        // AllSharedCardPools) must sort after block 2. The character-pool getter is
        // already sorted + cached by its own postfix at this point.
        HashSet<CardPoolModel>? characterPools = null;
        if (allPoolsSequence)
        {
            try
            {
                characterPools = [.. ModelDb.AllCharacterCardPools];
            }
            catch (Exception e)
            {
                Bootstrap.Log.Error($"ChaosBridge: pool order pass could not read AllCharacterCardPools for provenance: {e.Message}");
            }
        }

        // CB-3 fix (astra-advice 2026-09-12): persist the resolved provenance so
        // the comparator and the duplicate-id audit consume the SAME set instead
        // of re-deriving with null (which mis-blocked foreign shared pools into
        // block 1, ahead of the official colorless pool). Kept PERSISTENTLY:
        // the audit path must NEVER read AllCharacterCardPools itself - that
        // getter's postfix is Reorder, and reading it from a Compare call
        // re-enters Reorder, which re-reads the getter... a re-entry storm that
        // ended in a 0xc00000fd stack overflow at boot (2026-09-13, three live
        // crashes). The provenance set only ever GROWS here (worst case it
        // misses pools that were absent in earlier passes - Compare then falls
        // back to the pre-CB-3 classification for those, never crashes).
        _characterProvenance = characterPools;

        // CB-1 (measured 2026-09-15): this was a capturing lambda
        // (`pools.Count(p => BlockOf(p, characterPools) == 1)`), and the compiler allocates its
        // display-class frame at IL_0000 - BEFORE the ReferenceEquals fast path above - so every
        // pool read paid 24 B even when the sequence was already canonical. Measured with the
        // shipped DLL: 24.000 B/read unguarded vs 0.001 B/op guarded (4,800,000 B vs 136 B over
        // 200k reads). An explicit loop keeps the same semantics with no closure.
        int customCount = 0;
        foreach (CardPoolModel pool in pools)
        {
            if (BlockOf(pool, characterPools) == 1)
            {
                customCount++;
            }
        }
        if (customCount == 0)
        {
            // engine-only sequence (possibly with appended shared/foreign pools) is
            // already canonical — leave the engine's own cached sequence untouched
            verified = source;
            return source;
        }

        List<CardPoolModel> sorted = [.. pools.OrderBy(p => p, Comparer<CardPoolModel>.Create(Compare))];

        // CRITICAL: the getters short-circuit from ModelDb's private static cache fields
        // (materialized at Preload) — the sorted sequence must be written back or every
        // subsequent read returns the unsorted cache. Writing an already-sorted sequence
        // again is a no-op (idempotent).
        TryWriteCache(cacheField, sorted);

        verified = sorted;
        if (allPoolsSequence && !_orderLogEmitted)
        {
            _orderLogEmitted = true;
            Bootstrap.Log.Info($"ChaosBridge: deterministic pool order applied ({customCount} custom pools sorted)");
        }
        return sorted;
    }

    /// <summary>
    /// Total order over pools, equivalent to the stable block sort. Single source of
    /// truth for both the reorder and the rule-C audit's "ID-scan owner" verdict —
    /// they must never disagree about who wins a duplicate card id.
    /// Within-block ranks mirror the engine's own fixed arrays (ModelDb.AllCharacters /
    /// AllSharedCardPools order), so the engine-only case sorts to its input order.
    /// </summary>
    // CB-3: the provenance set captured by the last Reorder pass. PERSISTENT:
    // the duplicate-id audit runs OUTSIDE Reorder and must classify pools
    // without touching AllCharacterCardPools (whose postfix re-enters Reorder -
    // reading it from a Compare call caused a re-entry storm and a stack
    // overflow at boot). Null = no reorder has run yet: fall back to the
    // pre-CB-3 classification (unknown pools = block 1), which is the behavior
    // every shipped build had and cannot recurse.
    private static HashSet<CardPoolModel>? _characterProvenance;

    internal static int Compare(CardPoolModel a, CardPoolModel b)
    {
        var provenance = _characterProvenance;
        int blockA = BlockOf(a, provenance);
        int blockB = BlockOf(b, provenance);
        if (blockA != blockB)
        {
            return blockA.CompareTo(blockB);
        }
        if (blockA == 1)
        {
            return string.CompareOrdinal(a.Id.Entry, b.Id.Entry);
        }
        if (blockA == 0)
        {
            return Array.IndexOf(EngineCharacterPoolOrder, a.GetType()).CompareTo(Array.IndexOf(EngineCharacterPoolOrder, b.GetType()));
        }
        if (blockA == 2)
        {
            return Array.IndexOf(EngineSharedPoolOrder, a.GetType()).CompareTo(Array.IndexOf(EngineSharedPoolOrder, b.GetType()));
        }
        return 0; // block 3 has no cross-machine-stable handle — keep sequence order
    }

    // Engine fixed orders, from the decompiled ModelDb (AllCharacters / AllSharedCardPools
    // array literals). Drift here would silently change duplicate-id ownership.
    private static readonly Type[] EngineCharacterPoolOrder =
    [
        typeof(IroncladCardPool), typeof(SilentCardPool), typeof(RegentCardPool),
        typeof(NecrobinderCardPool), typeof(DefectCardPool),
    ];

    private static readonly Type[] EngineSharedPoolOrder =
    [
        typeof(ColorlessCardPool), typeof(CurseCardPool), typeof(DeprecatedCardPool),
        typeof(EventCardPool), typeof(QuestCardPool), typeof(StatusCardPool), typeof(TokenCardPool),
    ];

    private static int BlockOf(CardPoolModel pool, HashSet<CardPoolModel>? characterPools)
    {
        Type type = pool.GetType();
        if (Array.IndexOf(EngineCharacterPoolOrder, type) >= 0)
        {
            return 0;
        }
        if (Array.IndexOf(EngineSharedPoolOrder, type) >= 0)
        {
            return 2;
        }
        if (characterPools == null || characterPools.Contains(pool))
        {
            return 1; // custom/modded character pool
        }
        return 3; // foreign provenance in the combined sequence — after the shared pools
    }

    private static void TryWriteCache(string fieldName, List<CardPoolModel> sorted)
    {
        try
        {
            Traverse field = Traverse.Create(typeof(ModelDb)).Field(fieldName);
            if (!field.FieldExists())
            {
                WarnFieldWriteOnce(fieldName, "private cache field not found (engine update?) — sorting applies to the current call only");
                return;
            }
            field.SetValue(sorted);
        }
        catch (Exception e)
        {
            WarnFieldWriteOnce(fieldName, e.Message);
        }
    }

    private static void WarnFieldWriteOnce(string fieldName, string reason)
    {
        if (FieldWriteWarned.Add(fieldName))
        {
            Bootstrap.Log.Error($"ChaosBridge: could not write sorted order back to ModelDb.{fieldName}: {reason}");
        }
    }
}

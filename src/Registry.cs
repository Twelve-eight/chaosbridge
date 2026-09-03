#if CHAOSBRIDGE_AUTOANTHONY
using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace ChaosBridge;

/// <summary>
/// Lazy first-From scan (DEVELOP.md §6 invariant 2): ModelDb content tables are only
/// guaranteed populated once run activation starts — an initializer-time scan throws
/// (v0.1 smoke: KeyNotFoundException 'CHARACTER.IRONCLAD'). By the first From call
/// every mod assembly is in the AppDomain, so late-loaded characters are covered.
///
/// Registration tables hold no AutoAnthony references (ConcurrentDictionary of
/// Type/string only — invariant 1, the Spire1 beforefieldinit blocker).
/// </summary>
internal static class Registry
{
    internal static readonly ConcurrentDictionary<Type, string> RegisteredCharacters = new();
    internal static readonly ConcurrentDictionary<string, Type> EntryToCharacter = new();

    private static readonly HashSet<Type> EngineCharacters =
    [
        typeof(MegaCrit.Sts2.Core.Models.Characters.Ironclad),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Silent),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Defect),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Necrobinder),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Regent),
    ];

    private static bool _scanned;

    internal static void EnsureScanned()
    {
        if (_scanned)
        {
            return;
        }
        _scanned = true;
        ScanAndRegister(reportChanges: true, Bootstrap.Bridge);
    }

    /// <summary>
    /// Register every modded character (AllCharacters minus the engine five) that is
    /// opted in (config default: NATIVE — keep its own pool) and not already claimed
    /// by another bridge. NATIVE applies zero patches; other modes redirect the pool
    /// getter via PoolAssignment. The rule-C shared-card audit always inspects the
    /// character's NATIVE pool, read before any patch is mounted.
    /// </summary>
    internal static void ScanAndRegister(bool reportChanges, Harmony? harmony)
    {
        try
        {
            List<(string Entry, CardPoolModel Pool)> audited = [];
            foreach (CharacterModel character in ModelDb.AllCharacters)
            {
                Type type = character.GetType();
                if (EngineCharacters.Contains(type) || RegisteredCharacters.ContainsKey(type))
                {
                    continue;
                }

                string entry = ModelDb.GetId(type).Entry;
                PoolMode mode = ChaosBridgeConfig.MappingFor(entry);
                if (mode == PoolMode.Off)
                {
                    if (reportChanges)
                    {
                        Bootstrap.Log.Info($"ChaosBridge: {type.Name} ({entry}) excluded by config (Off).");
                    }
                    continue;
                }

                MethodInfo? getter = AccessTools.PropertyGetter(type, nameof(CharacterModel.CardPool));
                if (getter == null)
                {
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} has no CardPool getter — skipped.");
                    continue;
                }
                if (Harmony.GetPatchInfo(getter) != null)
                {
                    Bootstrap.Log.Info($"ChaosBridge: {type.Name} CardPool already patched by another bridge — deferring.");
                    continue;
                }

                if (TryNativePool(character, out CardPoolModel? pool))
                {
                    audited.Add((entry, pool));
                }

                if (mode != PoolMode.Native && (harmony == null || !PoolAssignment.PatchGetter(harmony, getter, mode)))
                {
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} needs a getter patch but none was applied — skipped.");
                    continue;
                }

                RegisteredCharacters[type] = entry;
                EntryToCharacter[entry] = type;
                if (reportChanges)
                {
                    string detail = mode == PoolMode.Native ? " (own library)" : "";
                    Bootstrap.Log.Info($"ChaosBridge: registered {type.Name} ({entry}) -> pool {mode.ToString().ToUpperInvariant()}{detail}.");
                }
            }
            AuditSharedCardIds(audited);
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge scan failed: {e.Message}");
        }
    }

    /// <summary>Native pool read + cache materialization. AllCards populates the pool's
    /// internal card caches; AllCardIds derives from it. Safe before activation: at
    /// first-From time ChaosRunDefinitions.IsRunActive is still false, and in Native
    /// mode the getter is never patched at all.</summary>
    private static bool TryNativePool(CharacterModel character, out CardPoolModel pool)
    {
        try
        {
            CardPoolModel native = character.CardPool;
            _ = native.AllCards.Count();
            pool = native;
            return true;
        }
        catch (Exception e)
        {
            pool = null!;
            Bootstrap.Log.Error($"ChaosBridge: {character.GetType().Name} native pool unreadable for audit: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Rule C (DEVELOP.md §4.3): duplicate card ids across pools are legal in the
    /// engine but resolve first-wins during CardModel.Pool's ID scan. This audit
    /// reports every shared id among modded native pools (pairwise) and between modded
    /// pools and the engine's fixed pools, naming the deterministic winner per rule B.
    /// Informational only — a failure here must never break registration.
    /// </summary>
    private static void AuditSharedCardIds(List<(string Entry, CardPoolModel Pool)> audited)
    {
        if (audited.Count == 0)
        {
            return;
        }
        try
        {
            List<(string Label, CardPoolModel Pool, HashSet<ModelId> Ids)> pools = audited
                .Select(a => (a.Entry, a.Pool, new HashSet<ModelId>(a.Pool.AllCardIds)))
                .ToList();

            void TryAddEngine(string label, Func<CardPoolModel?> lookup)
            {
                try
                {
                    if (lookup() is CardPoolModel pool)
                    {
                        pools.Add((label, pool, new HashSet<ModelId>(pool.AllCardIds)));
                    }
                }
                catch (Exception e)
                {
                    Bootstrap.Log.Error($"ChaosBridge: shared-card audit could not read {label}: {e.Message}");
                }
            }
            TryAddEngine("IroncladCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.IroncladCardPool>());
            TryAddEngine("SilentCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.SilentCardPool>());
            TryAddEngine("DefectCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.DefectCardPool>());
            TryAddEngine("NecrobinderCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.NecrobinderCardPool>());
            TryAddEngine("RegentCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.RegentCardPool>());
            TryAddEngine("ColorlessCardPool", () => ModelDb.CardPool<MegaCrit.Sts2.Core.Models.CardPools.ColorlessCardPool>());

            List<string> findings = [];
            int totalShared = 0;
            for (int i = 0; i < pools.Count; i++)
            {
                for (int j = i + 1; j < pools.Count; j++)
                {
                    List<ModelId> shared = pools[i].Ids.Intersect(pools[j].Ids).ToList();
                    if (shared.Count == 0)
                    {
                        continue;
                    }
                    totalShared += shared.Count;
                    (string Label, CardPoolModel Pool) winner =
                        PoolOrder.Compare(pools[i].Pool, pools[j].Pool) <= 0 ? (pools[i].Label, pools[i].Pool) : (pools[j].Label, pools[j].Pool);
                    findings.Add($"shared card {shared[0].Entry} (+{shared.Count - 1} more) in {pools[i].Label} & {pools[j].Label} — ID-scan owner: {winner.Pool.GetType().Name}");
                }
            }

            if (totalShared == 0)
            {
                Bootstrap.Log.Info($"ChaosBridge: shared-card audit: clean ({audited.Count} modded pools, no shared ids)");
                return;
            }
            Bootstrap.Log.Info($"ChaosBridge: shared-card audit: {totalShared} shared ids across {audited.Count} modded pools (deterministic order applied)");
            foreach (string finding in findings.Take(8))
            {
                Bootstrap.Log.Info($"ChaosBridge: shared-card audit: {finding}");
            }
            if (findings.Count > 8)
            {
                Bootstrap.Log.Info($"ChaosBridge: shared-card audit: ... {findings.Count - 8} more pairs suppressed");
            }
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: shared-card audit failed: {e.Message}");
        }
    }
}
#endif

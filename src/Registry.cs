using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace ChaosBridge;

/// <summary>
/// Lazy first-From scan (DEVELOP.md section 6 invariant 2): ModelDb content tables are only
/// guaranteed populated once run activation starts - an initializer-time scan throws
/// (v0.1 smoke: KeyNotFoundException 'CHARACTER.IRONCLAD'). By the first From call
/// every mod assembly is in the AppDomain, so late-loaded characters are covered.
///
/// Registration tables hold no AutoAnthony references (ConcurrentDictionary of
/// Type/string only - invariant 1, the Spire1 beforefieldinit blocker).
///
/// Scan state contract (D02):
///   - A scan commits ONLY after it completes. `_scanned` is never set before the
///     work: a throwing ModelDb read leaves the registry unscanned and retryable.
///   - A scan is one-shot-serialized by a lock, so two concurrent first-From calls
///     cannot both run it (and cannot interleave table writes).
///   - A scan that hit per-character failures is Partial and re-runs on the next
///     From; previously registered characters are already in the tables and are
///     skipped by the ContainsKey guard, so re-running is idempotent.
///   - Classified decisions (engine character / Off / already patched by another
///     bridge / registered) are terminal and recorded in Classified so a retry
///     does not re-log them; failures are NOT recorded and are retried.
///   - An empty character table is a Failed scan (content DB not ready), not a
///     successful one.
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

    // Terminal classification per character type: engine pool, config Off, another
    // bridge already owns the getter, or this bridge registered it. Failed items are
    // never added, so a later EnsureScanned retries exactly those.
    private static readonly HashSet<Type> Classified = [];

    private static readonly object ScanGate = new();
    private static bool _scanned;
    private static ChaosBridgePatchStatus _scanStatus = ChaosBridgePatchStatus.NotAttempted;
    private static string _scanDetail = "not attempted";
    private static int _pendingFailures;

    internal static ChaosBridgePatchStatus ScanStatus => _scanStatus;
    internal static string ScanDetail => _scanDetail;
    internal static int RegisteredCount => RegisteredCharacters.Count;
    internal static int PendingFailureCount => Volatile.Read(ref _pendingFailures);

    /// <summary>Scan once; retryable while the last scan reported Partial/Failed.
    /// Returns the status of this call (or the latched Applied status).</summary>
    internal static ChaosBridgePatchStatus EnsureScanned()
    {
        lock (ScanGate)
        {
            if (_scanned)
            {
                return _scanStatus;
            }
            return ScanAndRegister(reportChanges: true, Bootstrap.Bridge);
        }
    }

    /// <summary>
    /// Register every modded character (AllCharacters minus the engine five) that is
    /// opted in (config default: NATIVE - keep its own pool) and not already claimed
    /// by another bridge. NATIVE applies zero patches; other modes redirect the pool
    /// getter via PoolAssignment. The rule-C shared-card audit always inspects the
    /// character's NATIVE pool, read before any patch is mounted.
    /// </summary>
    internal static ChaosBridgePatchStatus ScanAndRegister(bool reportChanges, Harmony? harmony)
    {
        int failures = 0;
        int registered = 0;
        int seenCharacters = 0;
        try
        {
            List<(string Entry, CardPoolModel Pool)> audited = [];
            foreach (CharacterModel character in ModelDb.AllCharacters)
            {
                seenCharacters++;
                Type type = character.GetType();
                if (EngineCharacters.Contains(type) || Classified.Contains(type) || RegisteredCharacters.ContainsKey(type))
                {
                    continue;
                }

                string entry;
                PoolMode mode;
                try
                {
                    entry = ModelDb.GetId(type).Entry;
                    mode = ChaosBridgeConfig.MappingFor(entry);
                }
                catch (Exception e)
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} id/config resolution failed - will retry: {e.Message}");
                    continue;
                }

                if (mode == PoolMode.Off)
                {
                    Classified.Add(type);
                    if (reportChanges)
                    {
                        Bootstrap.Log.Info($"ChaosBridge: {type.Name} ({entry}) excluded by config (Off).");
                    }
                    continue;
                }

                MethodInfo? getter = AccessTools.PropertyGetter(type, nameof(CharacterModel.CardPool));
                if (getter == null)
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} has no CardPool getter - will retry.");
                    continue;
                }
                Patches? existingPatches = Harmony.GetPatchInfo(getter);
                if (existingPatches != null && !existingPatches.Owners.Contains(Bootstrap.ModId))
                {
                    Classified.Add(type);
                    Bootstrap.Log.Info($"ChaosBridge: {type.Name} CardPool already patched by another bridge - deferring.");
                    continue;
                }
                // Own leftover patch from an earlier interrupted scan: the getter is
                // already in the wanted state; fall through and finish registration.
                bool alreadyPatchedByUs = existingPatches != null;

                if (TryNativePool(character, out CardPoolModel? pool))
                {
                    audited.Add((entry, pool));
                }

                if (mode != PoolMode.Native && !alreadyPatchedByUs)
                {
                    if (harmony == null)
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} needs a getter patch but the Harmony instance is not ready - will retry.");
                        continue;
                    }
                    ChaosBridgePatchStatus getterStatus = PoolAssignment.PatchGetter(harmony, getter, mode);
                    if (getterStatus != ChaosBridgePatchStatus.Applied)
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} getter patch result {getterStatus} - will retry.");
                        continue;
                    }
                }

                Classified.Add(type);
                RegisteredCharacters[type] = entry;
                EntryToCharacter[entry] = type;
                registered++;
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
            failures++;
            Bootstrap.Log.Error($"ChaosBridge scan failed - will retry: {e.Message}");
        }

        // Commit state only after the pass: success latches, otherwise the scan stays
        // retryable. An empty character table means the content DB was not ready yet
        // (initializer-time state) - that must NOT latch as a successful scan.
        if (seenCharacters == 0 && failures == 0)
        {
            failures++;
            Bootstrap.Log.Error("ChaosBridge: character table is empty - content DB not ready; will retry.");
        }

        if (failures == 0)
        {
            _scanned = true;
            SetScanStatus(ChaosBridgePatchStatus.Applied, $"scanned; {registered} newly registered, {RegisteredCharacters.Count} total", 0);
        }
        else
        {
            SetScanStatus(ChaosBridgePatchStatus.Partial, $"{failures} pending failures; will retry", failures);
        }
        if (reportChanges || failures > 0)
        {
            Bootstrap.Log.Info($"ChaosBridge: registry scan {_scanStatus} ({_scanDetail}).");
        }
        return _scanStatus;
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
    /// Rule C (DEVELOP.md section 4.3): duplicate card ids across pools are legal in
    /// the engine but resolve first-wins during CardModel.Pool's ID scan. This audit
    /// reports every shared id among modded native pools (pairwise) and between modded
    /// pools and the engine's fixed pools, naming the deterministic winner per rule B.
    /// Informational only - a failure here must never break registration.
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
                    findings.Add($"shared card {shared[0].Entry} (+{shared.Count - 1} more) in {pools[i].Label} & {pools[j].Label} - ID-scan owner: {winner.Pool.GetType().Name}");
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

    private static void SetScanStatus(ChaosBridgePatchStatus status, string detail, int pendingFailures)
    {
        _scanStatus = status;
        _scanDetail = detail;
        Volatile.Write(ref _pendingFailures, pendingFailures);
    }
}

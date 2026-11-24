using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

namespace ChaosBridge;

/// <summary>
/// Rule B (DEVELOP.md Sec.4.3): deterministic ModelDb pool ordering.
///
/// CardModel.Pool resolves a card's owning pool first-wins over ModelDb.AllCardPools,
/// which the engine builds as AllCharacterCardPools.Concat(AllSharedCardPools). Custom
/// (modded) character pools therefore race in mod load order: two machines with the
/// same mod list can resolve a duplicate card id to DIFFERENT pools - transform
/// candidates and card frames diverge, MP saves split. This patch stabilizes the
/// sequence into blocks:
///   0 = the six engine character pools (original relative order),
///   1 = every other pool from the character-pool sequence, keyed by ModelId.Entry
///       (ordinal - the only cross-machine-stable handle),
///   2 = the seven engine shared pools (original relative order),
///   3 = anything else (ModelId.Entry ordinal, then type full name - the same
///       cross-machine handles as block 1 - after block 2); a complete tie keeps the
///       input order.
/// Block 3 is only ranked while at least one block-1 pool exists. With no block-1 pool
/// the customCount == 0 pass-through returns the input sequence untouched (the engine's
/// own cache is not written), so appended shared/foreign pools keep their relative order.
/// The sorted sequence is written back into ModelDb's private static cache fields -
/// the getters short-circuit from them once Preload() has materialized, so a pure
/// return-value fix would only apply to the very first read.
///
/// No AutoAnthony dependency and not gated on chaos runs: a universal determinism fix,
/// active in stub builds too. With zero custom pools the engine sequence is already
/// canonical and passes through untouched (vanilla-identical, engine cache untouched).
///
/// Reversibility (D09): Apply/Disable are a matched pair. Disable removes exactly the
/// (target, postfix method) pairs this feature mounted and restores the ModelDb cache
/// instances captured immediately before each overwrite. Restoration only proceeds
/// when the live field still holds exactly the instance this mod wrote; any foreign
/// value, missing field, or failed read-back is reported and left untouched (fail
/// closed). Re-enabling re-runs Apply, which first removes any leftover owned postfix.
/// </summary>
internal static class PoolOrder
{
    private static readonly object MountGate = new();
    private static ChaosBridgePatchStatus _status = ChaosBridgePatchStatus.NotAttempted;
    private static string _statusDetail = "not attempted";
    private static bool _orderLogEmitted;
    private static readonly HashSet<string> FieldWriteWarned = [];
    private static readonly object ProvenanceGate = new();
    private static bool _provenanceShrinkWarned;

    // Last sequence instance each postfix already verified/sorted. Both getters cache
    // their return value, so the same instance comes back on every call - the identity
    // check keeps the steady state O(1) (no re-sort, no re-allocation per read).
    private static IEnumerable<CardPoolModel>? _verifiedAllCardPools;
    private static IEnumerable<CardPoolModel>? _verifiedCharacterCardPools;

    // Exact (target, postfix) pairs of the last mount attempt. Retained across a
    // failed rollback so the next Apply can clean up even if target re-resolution
    // drifts, and retained after a verified mount so Disable can remove exactly the
    // pairs this feature mounted; cleared only after a verified cleanup.
    private static (string Name, MethodBase Target, MethodInfo Patch)[]? _mountedPlan;

    // Cache-restore bookkeeping for the two ModelDb private static fields. preMod is
    // the instance observed immediately before this mod's most recent overwrite;
    // lastWritten is the instance this mod wrote. Disable restores preMod only while
    // the live field still holds lastWritten (reference identity, fail closed).
    private static IEnumerable<CardPoolModel>? _preModAllCardPools;
    private static IEnumerable<CardPoolModel>? _lastWrittenAllCardPools;
    private static IEnumerable<CardPoolModel>? _preModCharacterCardPools;
    private static IEnumerable<CardPoolModel>? _lastWrittenCharacterCardPools;

    // Resolved-card invalidation state (see InvalidateResolvedCardPools): the private
    // CardModel._pool field, resolved once, plus a one-shot warning for engine drift.
    private static FieldInfo? _cardPoolCacheField;
    private static bool _cardPoolInvalidationWarned;

    /// <summary>Last mount outcome (D06 contract). Applied is the only terminal
    /// state: it is committed only after both target getters are positively verified
    /// through Harmony.GetPatchInfo (owner id AND exact postfix method). Partial and
    /// Failed never latch and are retried by the next Apply call.</summary>
    internal static ChaosBridgePatchStatus Status => _status;

    /// <summary>Human-readable reason for <see cref="Status"/> (targets, errors).</summary>
    internal static string StatusDetail => _statusDetail;

    internal static void Apply(Harmony harmony)
    {
        if (harmony == null)
        {
            return;
        }

        lock (MountGate)
        {
            // Config gate BEFORE the Applied latch (D09 gap 1): a disabled feature
            // must never report itself as mounted, and must never (re)mount. Fail
            // closed: if any earlier mount survived (for example a config edit that
            // bypassed OnConfigChanged), remove it now. Disable is reentrant on
            // MountGate and idempotent.
            // Out of run the LIVE config is authoritative (P1 S6): BaseLib's
            // restore-defaults path fires OnConfigReloaded only, and this call site
            // must re-mount deterministic ordering from the new value without being
            // masked by an earlier pending snapshot. Mid-run the latched view wins,
            // so an edit can never re-order the active run.
            bool orderEnabled = AutoAnthonyInterop.RawIsRunActive
                ? ChaosBridgeConfig.IsDeterministicPoolOrderEnabledForCurrentRun
                : ChaosBridgeConfig.IsDeterministicPoolOrderEnabled;
            if (!orderEnabled)
            {
                // Always delegate to Disable, including Failed states with no plan:
                // a concurrent getter may have written cache bookkeeping before a
                // mount verification failed and cleared _mountedPlan. Disable's
                // neverMounted fast path is idempotent and otherwise performs the
                // exact unpatch/cache cleanup required by the close contract.
                Disable(harmony);
                return;
            }
            if (_status == ChaosBridgePatchStatus.Applied)
            {
                return; // idempotence latch: patches must never be mounted twice
            }

            // Retry after Partial/Failed: drop exactly our own postfixes first so a
            // retry can never stack duplicate entries. Foreign patches and other
            // ChaosBridge features on the same target are not touched. If cleanup
            // cannot be completed, do NOT mount again (stay Partial, retry later).
            if (_status is ChaosBridgePatchStatus.Partial or ChaosBridgePatchStatus.Failed)
            {
                if (_mountedPlan != null && !UnpatchOwned(harmony, _mountedPlan))
                {
                    SetStatus(ChaosBridgePatchStatus.Partial, "leftover pool-order patches could not be removed - not mounting; will retry");
                    Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                    return;
                }
                _mountedPlan = null;
            }

            MethodInfo? allCardPools;
            MethodInfo? allCharacterCardPools;
            MethodInfo? allCardPoolsPostfix;
            MethodInfo? allCharacterCardPoolsPostfix;
            try
            {
                allCardPools = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCardPools));
                allCharacterCardPools = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCharacterCardPools));
                allCardPoolsPostfix = AccessTools.Method(typeof(PoolOrder), nameof(AllCardPoolsPostfix));
                allCharacterCardPoolsPostfix = AccessTools.Method(typeof(PoolOrder), nameof(AllCharacterCardPoolsPostfix));
            }
            catch (Exception e)
            {
                SetStatus(ChaosBridgePatchStatus.Failed, $"target resolution threw ({e.Message}) - deterministic order inactive; will retry");
                Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                return;
            }

            // Resolve every target before mounting anything: a partial feature is worse
            // than no feature, and fail-closed keeps vanilla pool order intact.
            List<string> missing = [];
            if (allCardPools == null) missing.Add("ModelDb.AllCardPools getter");
            if (allCharacterCardPools == null) missing.Add("ModelDb.AllCharacterCardPools getter");
            if (allCardPoolsPostfix == null) missing.Add("AllCardPoolsPostfix method");
            if (allCharacterCardPoolsPostfix == null) missing.Add("AllCharacterCardPoolsPostfix method");
            if (missing.Count > 0)
            {
                SetStatus(ChaosBridgePatchStatus.Failed,
                    $"target method missing [{string.Join(", ", missing)}] - deterministic order inactive; will retry");
                Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                return;
            }

            (string Name, MethodBase Target, MethodInfo Patch)[] plan =
            [
                (nameof(ModelDb.AllCardPools), allCardPools!, allCardPoolsPostfix!),
                (nameof(ModelDb.AllCharacterCardPools), allCharacterCardPools!, allCharacterCardPoolsPostfix!),
            ];
            _mountedPlan = plan;

            try
            {
                foreach (var entry in plan)
                {
                    if (IsMounted(entry.Target, harmony.Id, entry.Patch))
                    {
                        continue; // already mounted by an earlier attempt
                    }
                    harmony.Patch(entry.Target, postfix: new HarmonyMethod(entry.Patch));
                }
            }
            catch (Exception e)
            {
                bool clean = UnpatchOwned(harmony, plan);
                _mountedPlan = clean ? null : plan;
                SetStatus(clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial,
                    clean
                        ? $"mount failed and leftovers removed ({e.Message}) - deterministic order inactive; will retry"
                        : $"mount failed and cleanup failed ({e.Message}) - leftover patches may remain; will retry");
                Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                return;
            }

            List<string> unverified = [];
            foreach (var entry in plan)
            {
                bool mounted;
                try
                {
                    mounted = IsMounted(entry.Target, harmony.Id, entry.Patch);
                }
                catch (Exception e)
                {
                    mounted = false;
                    Bootstrap.Log.Error($"ChaosBridge: pool-order verification on {entry.Name} threw: {e.Message}");
                }
                if (!mounted)
                {
                    unverified.Add(entry.Name);
                }
            }
            if (unverified.Count > 0)
            {
                bool clean = UnpatchOwned(harmony, plan);
                _mountedPlan = clean ? null : plan;
                SetStatus(clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial,
                    clean
                        ? $"verification failed for [{string.Join(", ", unverified)}] - leftovers removed; will retry"
                        : $"verification failed for [{string.Join(", ", unverified)}] - cleanup failed; will retry");
                Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                return;
            }

            // The plan is deliberately retained after a verified mount: Disable() must
            // remove exactly these (target, postfix) pairs when the config is turned off.
            SetStatus(ChaosBridgePatchStatus.Applied, $"all {plan.Length} pool-order postfixes verified");
            Bootstrap.Log.Info("ChaosBridge: deterministic pool order patches mounted and verified (2 postfixes).");
        }
    }

    /// <summary>
    /// Run-boundary reconciliation (D09 extension). Global behavior groups cannot
    /// change identity in the middle of a run, so a mid-run config edit is held and
    /// this method is called on the true -> false edge: if the new run's latched gate
    /// is disabled, the owned postfixes are removed and the pre-mod ModelDb cache
    /// instances are restored; if it is enabled, Apply retries any incomplete mount.
    /// Out of run the live gate is authoritative.
    /// </summary>
    internal static void Reconcile(Harmony harmony)
    {
        if (harmony == null)
        {
            return;
        }
        if (ChaosBridgeConfig.IsDeterministicPoolOrderEnabledForCurrentRun)
        {
            Apply(harmony);
        }
        else
        {
            Disable(harmony);
        }
        // Reconcile is also the retry point after a failed close; retry once more
        // so a transient unpatch/cache-restore failure is attempted at this edge.
        if (!ChaosBridgeConfig.IsDeterministicPoolOrderEnabledForCurrentRun
            && Status == ChaosBridgePatchStatus.Partial)
        {
            Disable(harmony);
        }
    }

    /// <summary>
    /// Reverse the mount exactly (D09): remove only this feature's (target, postfix
    /// method) pairs and restore the ModelDb cache instances this mod overwrote.
    /// Returns false and leaves status Partial when any step cannot be positively
    /// verified - a partial close is never reported as success. Idempotent: safe to
    /// call when nothing is mounted, and safe to call again after a failed attempt.
    /// Foreign patches are never touched: Unpatch is keyed on this feature's private
    /// postfix MethodInfo and the follow-up verification additionally requires the
    /// owner id. The in-postfix config gate keeps sorting off even if unpatching
    /// itself fails.
    /// </summary>
    internal static bool Disable(Harmony harmony)
    {
        if (harmony == null)
        {
            return false;
        }

        lock (MountGate)
        {
            (string Name, MethodBase Target, MethodInfo Patch)[]? plan = _mountedPlan;
            bool neverMounted = plan == null
                && _status == ChaosBridgePatchStatus.NotAttempted
                && _lastWrittenAllCardPools == null
                && _lastWrittenCharacterCardPools == null;
            if (neverMounted)
            {
                // Quiet on repeat calls: this path runs on every config edit while the
                // feature is off, and there is nothing to undo.
                _verifiedAllCardPools = null;
                _verifiedCharacterCardPools = null;
                SetStatus(ChaosBridgePatchStatus.NotAttempted, "disabled by config (nothing mounted)");
                return true;
            }

            bool unpatchClean;
            if (plan != null)
            {
                unpatchClean = UnpatchOwned(harmony, plan);
            }
            else
            {
                // Failed/Partial retries may have dropped the plan after a verified
                // cleanup. Re-probe the exact (getter, postfix method) pairs so the
                // absence of an owned entry is positively verified rather than
                // assumed; only resolution/Harmony errors stay fail closed.
                unpatchClean = TryProbeUnpatch(harmony, out string probeDetail);
                if (!unpatchClean)
                {
                    Bootstrap.Log.Error($"ChaosBridge: pool-order disable probe failed: {probeDetail}");
                }
            }

            bool restoreAll = TryRestoreCache("_allCardPools",
                ref _lastWrittenAllCardPools, ref _preModAllCardPools, out bool restoredAll, out string? restoreAllError);
            bool restoreCharacter = TryRestoreCache("_allCharacterCardPools",
                ref _lastWrittenCharacterCardPools, ref _preModCharacterCardPools, out bool restoredCharacter, out string? restoreCharacterError);

            // Re-enable must start from a fresh verification cycle.
            _verifiedAllCardPools = null;
            _verifiedCharacterCardPools = null;

            if (!unpatchClean || !restoreAll || !restoreCharacter)
            {
                string detail = "disable incomplete ["
                    + (unpatchClean ? "unpatch=clean" : "unpatch=FAILED")
                    + (restoreAll ? (restoredAll ? ", _allCardPools=restored" : ", _allCardPools=mod-value-not-live") : $", _allCardPools=FAILED({restoreAllError})")
                    + (restoreCharacter ? (restoredCharacter ? ", _allCharacterCardPools=restored" : ", _allCharacterCardPools=mod-value-not-live") : $", _allCharacterCardPools=FAILED({restoreCharacterError})")
                    + "]; will retry";
                SetStatus(ChaosBridgePatchStatus.Partial, detail);
                Bootstrap.Log.Error($"ChaosBridge: {_statusDetail}");
                return false;
            }

            _mountedPlan = null;
            _orderLogEmitted = false; // a later re-enable must be observable again
            SetStatus(ChaosBridgePatchStatus.NotAttempted,
                "disabled by config; pool-order postfixes removed; no mod-written cache remains live");
            Bootstrap.Log.Info(
                "ChaosBridge: deterministic pool order disabled; owned postfixes removed ("
                + $"_allCardPools: {(restoredAll ? "pre-mod value restored" : "mod value no longer live")}, "
                + $"_allCharacterCardPools: {(restoredCharacter ? "pre-mod value restored" : "mod value no longer live")}).");
            return true;
        }
    }

    /// <summary>Strict positive verification: the exact postfix method must be present
    /// in the target's patch table under this Harmony instance's owner id. Any other
    /// owner or patch method is not accepted as our mount.</summary>
    private static bool IsMounted(MethodBase target, string ownerId, MethodInfo patch)
    {
        Patches? info = Harmony.GetPatchInfo(target);
        return info != null && info.Postfixes.Any(p => p.owner == ownerId && p.PatchMethod == patch);
    }

    /// <summary>Remove exactly this feature's postfixes (matched by patch method) from
    /// the plan's targets and verify they are gone. Harmony's Unpatch(original, patch)
    /// removes only entries whose PatchMethod is this exact MethodInfo (decompiled
    /// source: PatchInfo.RemovePatch filters on PatchMethod), so foreign patches and
    /// other ChaosBridge features on the same target are never touched. Returns true
    /// when no owned entry remains.</summary>
    private static bool UnpatchOwned(Harmony harmony, (string Name, MethodBase Target, MethodInfo Patch)[] plan)
    {
        bool clean = true;
        foreach (var entry in plan)
        {
            try
            {
                if (IsMounted(entry.Target, harmony.Id, entry.Patch))
                {
                    harmony.Unpatch(entry.Target, entry.Patch);
                }
            }
            catch (Exception e)
            {
                clean = false;
                Bootstrap.Log.Error($"ChaosBridge: pool-order cleanup on {entry.Name} failed: {e.Message}");
            }
        }
        foreach (var entry in plan)
        {
            try
            {
                if (IsMounted(entry.Target, harmony.Id, entry.Patch))
                {
                    clean = false;
                }
            }
            catch (Exception e)
            {
                clean = false;
                Bootstrap.Log.Error($"ChaosBridge: pool-order cleanup verification on {entry.Name} failed: {e.Message}");
            }
        }
        return clean;
    }

    private static void SetStatus(ChaosBridgePatchStatus status, string detail)
    {
        _status = status;
        _statusDetail = detail;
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
        // Steady state: both getters cache their return value, so the same instance
        // comes back on every call. Identity check only - no lock, no allocation.
        if (ReferenceEquals(source, verified))
        {
            return source; // already canonical (our frozen sorted list, or a pass-through sequence)
        }

        // Slow path (first read, or the engine replaced the cached instance):
        // serialize with Apply/Disable. MountGate also closes the in-flight race -
        // a Reorder entered just before Disable waits here, then re-checks the config
        // gate and returns the original sequence without touching the cache.
        lock (MountGate)
        {
            if (!ChaosBridgeConfig.IsDeterministicPoolOrderEnabledForCurrentRun)
            {
                return source;
            }
            if (ReferenceEquals(source, verified))
            {
                return source;
            }
            return ReorderLocked(source, cacheField, ref verified, allPoolsSequence);
        }
    }

    private static IEnumerable<CardPoolModel> ReorderLocked(IEnumerable<CardPoolModel> source, string cacheField,
        ref IEnumerable<CardPoolModel>? verified, bool allPoolsSequence)
    {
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
        // as a custom character pool (block 1) if it came from the character-pool sequence.
        // The character-pool getter is already sorted and cached by its own postfix.
        HashSet<CardPoolModel>? observedCharacterPools;
        if (allPoolsSequence)
        {
            try
            {
                observedCharacterPools = [.. ModelDb.AllCharacterCardPools];
            }
            catch (Exception e)
            {
                observedCharacterPools = null;
                Bootstrap.Log.Error($"ChaosBridge: pool order pass could not read AllCharacterCardPools for provenance: {e.Message}");
            }
        }
        else
        {
            // Every non-engine pool returned by AllCharacterCardPools is character
            // provenance. Capture it even when AllCardPools has not been read yet.
            observedCharacterPools = [.. pools];
        }

        // Provenance is an append-only identity set. A transiently incomplete or
        // failed getter read must not demote a previously known character pool to
        // block 3 or erase the shared-card audit's owner decision. Compare reads the
        // last published immutable snapshot and never calls a getter recursively.
        HashSet<CardPoolModel>? characterPools = MergeProvenance(observedCharacterPools);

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
            // No block-1 pool: pass through untouched and do not write the engine cache.
            // This is not a canonicality claim - appended block-3 pools keep their input
            // relative order here because Compare never runs for this sequence.
            verified = source;
            return source;
        }

        List<CardPoolModel> sorted = [.. pools.OrderBy(p => p, Comparer<CardPoolModel>.Create(Compare))];

        // CRITICAL: the getters short-circuit from ModelDb's private static cache fields
        // (materialized at Preload) - the sorted sequence must be written back or every
        // subsequent read returns the unsorted cache. Writing an already-sorted sequence
        // again is a no-op (idempotent). If the field is missing or the write cannot be
        // verified, fail closed: leave the original sequence in place and do not mark it
        // as canonical, so every read keeps retrying (the drift is logged once per field).
        bool written = allPoolsSequence
            ? TryWriteCache(cacheField, sorted, ref _lastWrittenAllCardPools, ref _preModAllCardPools)
            : TryWriteCache(cacheField, sorted, ref _lastWrittenCharacterCardPools, ref _preModCharacterCardPools);
        if (!written)
        {
            return source;
        }

        // The sorted sequence is now live in ModelDb's cache, but CardModel.Pool memoizes
        // its owner in the private instance field _pool (host CardModel.cs:45,363-377)
        // and ModelDb.Preload resolves every card once the caches exist
        // (OneTimeInitialization.cs:103). Any mount or re-sort that happens after those
        // reads - the out-of-run config toggle, a retry after a failed mount, or an engine
        // cache invalidation followed by a content change - would otherwise leave already
        // resolved cards (and their portrait/frame paths, CardModel.cs:165,346) on the
        // previous order while the cache claims to be deterministic. Only the combined
        // sequence is invalidated: Card.Pool reads ModelDb.AllCardPools, never
        // AllCharacterCardPools. Disable deliberately does not invalidate - the accepted
        // contract leaves existing card references alone.
        if (allPoolsSequence)
        {
            InvalidateResolvedCardPools();
        }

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
    /// truth for both the reorder and the rule-C audit's "ID-scan owner" verdict -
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

    private static HashSet<CardPoolModel>? MergeProvenance(HashSet<CardPoolModel>? observed)
    {
        if (observed == null || observed.Count == 0)
        {
            return System.Threading.Volatile.Read(ref _characterProvenance);
        }

        lock (ProvenanceGate)
        {
            HashSet<CardPoolModel>? previous = _characterProvenance;
            if (previous != null && !previous.IsSubsetOf(observed) && !_provenanceShrinkWarned)
            {
                _provenanceShrinkWarned = true;
                Bootstrap.Log.Error("ChaosBridge: character-pool provenance snapshot shrank; retaining the append-only union.");
            }

            HashSet<CardPoolModel> merged = previous == null
                ? new HashSet<CardPoolModel>(observed)
                : new HashSet<CardPoolModel>(previous);
            merged.UnionWith(observed);
            _characterProvenance = merged;
            return merged;
        }
    }

    internal static int Compare(CardPoolModel a, CardPoolModel b)
    {
        HashSet<CardPoolModel>? provenance = System.Threading.Volatile.Read(ref _characterProvenance);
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
        // Block 3: a pool in the combined sequence that no character owns. Its engine
        // position is mod load order, which the loader does not make stable (equal-priority
        // mods come out of a PriorityQueue heap; see docs/knowledge/sts2/systems/mod-loading.md
        // 1.5/6.4), so ModelId.Entry is the only cross-machine handle - the same argument that
        // sorts block 1. Type name breaks Entry ties (two mods may ship the same pool Entry);
        // a complete tie keeps sequence order.
        int byEntry = string.CompareOrdinal(a.Id.Entry, b.Id.Entry);
        return byEntry != 0
            ? byEntry
            : string.CompareOrdinal(a.GetType().FullName, b.GetType().FullName);
    }

    // Engine fixed orders, from the decompiled ModelDb (AllCharacters / AllSharedCardPools
    // array literals). Drift here would silently change duplicate-id ownership.
    private static readonly Type[] EngineCharacterPoolOrder =
    [
        typeof(IroncladCardPool), typeof(SilentCardPool), typeof(RegentCardPool),
        typeof(NecrobinderCardPool), typeof(DefectCardPool), typeof(FoolCardPool),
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
        return 3; // foreign provenance in the combined sequence - after the shared pools
    }

    /// <summary>
    /// Overwrite a ModelDb private static cache field with the sorted sequence,
    /// remembering exactly which instance was replaced (for Disable) and which
    /// instance this mod wrote (for restore verification). Returns false - without
    /// touching the field - when the field is missing, holds an unexpected type, or
    /// the write throws. Fail closed: the caller keeps the original sequence.
    /// </summary>
    private static bool TryWriteCache(string fieldName, List<CardPoolModel> sorted,
        ref IEnumerable<CardPoolModel>? lastWritten, ref IEnumerable<CardPoolModel>? preMod)
    {
        try
        {
            Traverse field = Traverse.Create(typeof(ModelDb)).Field(fieldName);
            if (!field.FieldExists())
            {
                WarnFieldWriteOnce(fieldName, "private cache field not found (engine update?) - leaving the original sequence untouched (fail closed)");
                return false;
            }

            object? current = field.GetValue();
            if (!ReferenceEquals(current, lastWritten))
            {
                // First write of a cycle, or another writer replaced the field since
                // our last write: snapshot the exact instance we are about to replace.
                preMod = current as IEnumerable<CardPoolModel>;
                if (current != null && preMod == null)
                {
                    WarnFieldWriteOnce(fieldName, $"live cache has unexpected type {current.GetType().FullName} - leaving it untouched (fail closed)");
                    return false;
                }
            }

            field.SetValue(sorted);
            // Book the write BEFORE the read-back probe: if SetValue succeeded but the
            // probe throws, the field already holds this instance and Disable must
            // still be able to restore it.
            lastWritten = sorted;
            if (!ReferenceEquals(field.GetValue(), sorted))
            {
                WarnFieldWriteOnce(fieldName, "write did not verify (read-back mismatch) - restore bookkeeping retained (fail closed)");
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            WarnFieldWriteOnce(fieldName, e.Message);
            return false;
        }
    }

    /// <summary>
    /// Plan-free cleanup used by Disable after Failed/Partial cycles. Resolves the
    /// exact getter/postfix pairs again and removes only owned entries. A pair whose
    /// getter or postfix method cannot be resolved cannot have been mounted (Apply
    /// resolves both before mounting), so it counts as verified clean; a resolution
    /// or Harmony query exception is a fail-closed error.
    /// </summary>
    private static bool TryProbeUnpatch(Harmony harmony, out string detail)
    {
        detail = "probe clean";
        List<(string Name, MethodBase Target, MethodInfo Patch)> pairs = [];
        try
        {
            MethodInfo? allCardPools = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCardPools));
            MethodInfo? characterCardPools = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCharacterCardPools));
            MethodInfo? allCardPoolsPostfix = AccessTools.Method(typeof(PoolOrder), nameof(AllCardPoolsPostfix));
            MethodInfo? characterCardPoolsPostfix = AccessTools.Method(typeof(PoolOrder), nameof(AllCharacterCardPoolsPostfix));
            if (allCardPools != null && allCardPoolsPostfix != null)
            {
                pairs.Add((nameof(ModelDb.AllCardPools), allCardPools!, allCardPoolsPostfix!));
            }
            if (characterCardPools != null && characterCardPoolsPostfix != null)
            {
                pairs.Add((nameof(ModelDb.AllCharacterCardPools), characterCardPools!, characterCardPoolsPostfix!));
            }
        }
        catch (Exception e)
        {
            detail = $"pair resolution threw: {e.Message}";
            return false;
        }
        return UnpatchOwned(harmony, pairs.ToArray());
    }

    /// <summary>
    /// Restore a cache field to the instance this mod replaced. Only the exact
    /// identity case is allowed to write: the live field must still hold the instance
    /// this mod wrote. A null field is accepted as "engine will lazily rebuild" (our
    /// instance is no longer live). Any other live instance belongs to another writer
    /// - our value is already gone, so it is never overwritten; the event is logged
    /// and the bookkeeping cleared without claiming a vanilla restore. Returns true
    /// when nothing this mod wrote remains live in the field.
    /// </summary>
    private static bool TryRestoreCache(string fieldName,
        ref IEnumerable<CardPoolModel>? lastWritten, ref IEnumerable<CardPoolModel>? preMod,
        out bool restored, out string? error)
    {
        error = null;
        restored = false;
        if (lastWritten == null)
        {
            return true; // this mod never overwrote this field
        }

        try
        {
            Traverse field = Traverse.Create(typeof(ModelDb)).Field(fieldName);
            if (!field.FieldExists())
            {
                error = "private cache field not found (engine update?)";
                return false;
            }

            object? current = field.GetValue();
            if (current == null)
            {
                // The engine (or another writer) cleared the field; the getter will
                // lazily rebuild it, so nothing this mod wrote is live.
                lastWritten = null;
                preMod = null;
                return true;
            }

            if (!ReferenceEquals(current, lastWritten))
            {
                // Another writer (or the engine) replaced the field after our write:
                // our instance is no longer live, so there is nothing of ours to
                // restore and nothing of theirs to overwrite. Never claim that this
                // restored a vanilla value - only report that our value is gone.
                Bootstrap.Log.Error($"ChaosBridge: ModelDb.{fieldName} no longer holds this mod's sorted cache (another writer replaced it); leaving the live value untouched.");
                lastWritten = null;
                preMod = null;
                return true;
            }

            field.SetValue(preMod!);
            object? after = field.GetValue();
            if (!ReferenceEquals(after, preMod))
            {
                error = "restore write did not verify (read-back mismatch)";
                return false;
            }

            restored = true; // verified write-back of the pre-mod value (may be null)
            lastWritten = null;
            preMod = null;
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>
    /// Clear CardModel's memoized pool owner for every registered card so the next
    /// Card.Pool read resolves against the sequence this mod just verified. The field
    /// is private per-instance state (CardModel.cs:45); ModelDb.All is the content
    /// dictionary and never reads a pool getter, so this cannot re-enter a postfix.
    /// Best effort by design: a missing field or a failed write is logged once and the
    /// already verified ModelDb cache write stands - new resolutions still follow the
    /// deterministic order. Only canonical models are visited; AbstractModel.MutableClone is
    /// a MemberwiseClone (AbstractModel.cs:171-178) and CardModel.DeepCloneFields
    /// (CardModel.cs:1314-1353) does not clear _pool, so pre-existing mutable clones and
    /// clones made from a canonical that still holds an owner keep their memoized pool.
    /// The declared apply paths are out-of-run (boot before any clone, or the out-of-run
    /// config reconcile), where no live clone exists.
    /// </summary>
    private static void InvalidateResolvedCardPools()
    {
        try
        {
            FieldInfo? field = _cardPoolCacheField ??= typeof(CardModel).GetField(
                "_pool", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null)
            {
                if (!_cardPoolInvalidationWarned)
                {
                    _cardPoolInvalidationWarned = true;
                    Bootstrap.Log.Error("ChaosBridge: CardModel._pool not found (engine update?) - cards already resolved keep the previous pool order.");
                }
                return;
            }

            int cleared = 0;
            foreach (AbstractModel model in ModelDb.All)
            {
                if (model is not CardModel card)
                {
                    continue;
                }
                if (field.GetValue(card) == null)
                {
                    continue;
                }
                field.SetValue(card, null);
                cleared++;
            }

            if (cleared > 0)
            {
                Bootstrap.Log.Info($"ChaosBridge: deterministic pool order invalidated {cleared} resolved card pool reference(s).");
            }
        }
        catch (Exception e)
        {
            if (!_cardPoolInvalidationWarned)
            {
                _cardPoolInvalidationWarned = true;
                Bootstrap.Log.Error($"ChaosBridge: resolved card-pool invalidation failed ({e.Message}) - cards already resolved keep the previous order; the sorted cache write stands.");
            }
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

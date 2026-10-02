using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;

namespace ChaosBridge;

/// <summary>
/// ChaosBridge patch-mount outcome vocabulary (D02 contract). Every Apply/PatchGetter
/// returns one of these so a caller can tell "nothing left to do" from "half mounted"
/// and "failed to mount"; Partial/Failed are always retryable, Applied is terminal.
/// </summary>
internal enum ChaosBridgePatchStatus
{
    NotAttempted,
    Applied,
    Partial,
    Failed,
}

/// <summary>
/// Transform-batch dedup (user order 2026-09-08: "查所有双代卡,消重").
///
/// Symptom: Pandora's Box transforms every Strike/Defend with an independent
/// rng.NextItem over the pool - the same generated (or vanilla) card can be
/// produced twice in one batch (observed: two identical CHAOS_CARD069 from
/// one PandorasBox, run seed AZ49CAAUZK0F, floor 18).
///
/// Fix: CardCmd.Transform(IEnumerable, Rng, style) is the single funnel every
/// batch transform goes through. A PREFIX pushes a batch-scoped exclusion set
/// (thread-static); a FINALIZER pops it. While a batch is active, a PREFIX on
/// CardFactory.CreateRandomCardForTransform(original, isInCombat, rng)
/// reimplements the sampling WITHOUT replacement: same option enumeration,
/// same rng, but NextItem over options minus ids already produced in this
/// batch. Deterministic on both MP ends (same inputs -> same filtered list).
///
/// Scope: ALL cards in one batch, not only generated ones - a transform batch
/// handing out two copies of the same card is wrong for vanilla cards too.
/// Single-card transforms (TransformToRandom / single CardTransformation) also
/// pass through here; with a one-element batch the set can never trigger a
/// re-roll, so behavior is vanilla-identical for them.
///
/// State contract (D02):
///   - The four target methods are resolved BEFORE any mount. A missing target
///     aborts the whole feature without mounting anything (fail closed, vanilla
///     behavior preserved) and never latches.
///   - A mount failure unpins everything this feature mounted (Harmony.Unpatch
///     filtered by our Harmony id) so no half-feature is left live; the result
///     is Failed (clean) or Partial (cleanup itself failed) and retryable.
///   - Applied requires every mount to be positively verified through
///     Harmony.GetPatchInfo; Partial/Failed are re-attempted on the next call.
/// </summary>
internal static class TransformBatchDedup
{
    private static readonly object MountGate = new();

    private static ChaosBridgePatchStatus _status = ChaosBridgePatchStatus.NotAttempted;
    private static string _statusDetail = "not attempted";

    [ThreadStatic]
    internal static HashSet<string>? ActiveBatchExclusions;

    [ThreadStatic]
    private static int _batchDepth;

    /// <summary>Last mount outcome. Readable by the main session/tests without a build.</summary>
    internal static ChaosBridgePatchStatus Status => _status;

    /// <summary>Human-readable reason for <see cref="Status"/> (targets, counts, errors).</summary>
    internal static string StatusDetail => _statusDetail;

    /// <summary>Test observability: current batch exclusion count on this thread (0 when no batch).</summary>
    internal static int ActiveExclusionCount => ActiveBatchExclusions?.Count ?? 0;

    internal static ChaosBridgePatchStatus Apply(Harmony harmony)
    {
        if (harmony == null)
        {
            return _status;
        }
        lock (MountGate)
        {
            if (_status == ChaosBridgePatchStatus.Applied)
            {
                return _status; // terminal success; idempotent
            }

            // Retry after Partial/Failed: drop our own leftovers first so a retry
            // can never stack duplicate prefix/finalizer entries. Filtered by our
            // Harmony id, so other mods' patches on the same methods stay intact.
            // If cleanup cannot be completed, do NOT mount again (stacking would
            // duplicate prefixes/finalizers); stay Partial and retry later.
            if (_status is ChaosBridgePatchStatus.Partial or ChaosBridgePatchStatus.Failed)
            {
                if (!UnpatchOwned(harmony))
                {
                    SetStatus(ChaosBridgePatchStatus.Partial, "leftover patches could not be removed - not mounting; will retry");
                    Bootstrap.Log.Error($"TransformBatchDedup: {_statusDetail}");
                    return _status;
                }
            }

            Mount(harmony);
            return _status;
        }
    }

    private static void Mount(Harmony harmony)
    {
        MethodInfo? transform = AccessTools.Method(typeof(CardCmd), nameof(CardCmd.Transform),
            new[] { typeof(IEnumerable<CardTransformation>), typeof(Rng), typeof(CardPreviewStyle) });
        MethodInfo? createRandom = AccessTools.Method(typeof(CardFactory), nameof(CardFactory.CreateRandomCardForTransform),
            new[] { typeof(CardModel), typeof(bool), typeof(Rng) });

        // Resolve every target before mounting anything: a partial feature is worse
        // than no feature, and fail-closed keeps vanilla transform semantics intact.
        if (transform == null || createRandom == null)
        {
            SetStatus(ChaosBridgePatchStatus.Failed,
                $"target method missing (CardCmd.Transform={(transform == null ? "missing" : "ok")}, " +
                $"CardFactory.CreateRandomCardForTransform={(createRandom == null ? "missing" : "ok")}) - vanilla behavior kept; will retry");
            Bootstrap.Log.Error($"TransformBatchDedup: {_statusDetail}");
            return;
        }

        List<(string Name, MethodBase Target, MethodInfo Patch, HarmonyPatchType Type)> plan =
        [
            ("Transform.prefix", transform, AccessTools.Method(typeof(TransformBatchDedup), nameof(BatchBegin))!, HarmonyPatchType.Prefix),
            ("Transform.finalizer", transform, AccessTools.Method(typeof(TransformBatchDedup), nameof(BatchEnd))!, HarmonyPatchType.Finalizer),
            ("CreateRandom.prefix", createRandom, AccessTools.Method(typeof(TransformBatchDedup), nameof(DedupSampleGuarded))!, HarmonyPatchType.Prefix),
            ("CreateRandom.postfix", createRandom, AccessTools.Method(typeof(TransformBatchDedup), nameof(RecordResult))!, HarmonyPatchType.Postfix),
        ];

        List<string> mounted = [];
        try
        {
            foreach (var entry in plan)
            {
                HarmonyMethod hm = new(entry.Patch);
                harmony.Patch(entry.Target,
                    prefix: entry.Type == HarmonyPatchType.Prefix ? hm : null,
                    postfix: entry.Type == HarmonyPatchType.Postfix ? hm : null,
                    finalizer: entry.Type == HarmonyPatchType.Finalizer ? hm : null);
                mounted.Add(entry.Name);
            }
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"TransformBatchDedup: mount failed after [{string.Join(", ", mounted)}]: {e.Message}");
            bool clean = UnpatchOwned(harmony);
            SetStatus(clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial,
                clean
                    ? $"mount failed and leftovers removed ({e.Message}) - vanilla behavior kept; will retry"
                    : $"mount failed and cleanup failed ({e.Message}) - leftover patches may remain; will retry");
            return;
        }

        List<string> unverified;
        try
        {
            unverified = VerifyMounted(harmony, plan);
        }
        catch (Exception e)
        {
            unverified = ["<verification threw>"];
            Bootstrap.Log.Error($"TransformBatchDedup: verification threw: {e.Message}");
        }
        if (unverified.Count > 0)
        {
            bool clean = UnpatchOwned(harmony);
            SetStatus(clean ? ChaosBridgePatchStatus.Failed : ChaosBridgePatchStatus.Partial,
                clean
                    ? $"verification failed for [{string.Join(", ", unverified)}] - leftovers removed; will retry"
                    : $"verification failed for [{string.Join(", ", unverified)}] - cleanup failed; will retry");
            Bootstrap.Log.Error($"TransformBatchDedup: {_statusDetail}");
            return;
        }

        SetStatus(ChaosBridgePatchStatus.Applied, $"all {plan.Count} mounts verified");
        Bootstrap.Log.Info("TransformBatchDedup: transform batches are now without replacement (4 mounts verified).");
    }

    /// <summary>Positive verification: every planned (target, patch method, type) pair
    /// must be present in Harmony's patch table. Any other mod's entries are ignored.</summary>
    private static List<string> VerifyMounted(Harmony harmony, List<(string Name, MethodBase Target, MethodInfo Patch, HarmonyPatchType Type)> plan)
    {
        List<string> unverified = [];
        foreach (var entry in plan)
        {
            Patches? info = Harmony.GetPatchInfo(entry.Target);
            if (info == null)
            {
                unverified.Add(entry.Name);
                continue;
            }
            ReadOnlyCollection<Patch>? entries = entry.Type switch
            {
                HarmonyPatchType.Prefix => info.Prefixes,
                HarmonyPatchType.Postfix => info.Postfixes,
                HarmonyPatchType.Finalizer => info.Finalizers,
                _ => null,
            };
            // A same-owner entry with a different method is not our planned mount.
            // Require both the owner and exact PatchMethod so stale or wrong callbacks
            // cannot be reported as Applied.
            bool found = entries != null && entries.Any(p => p.owner == harmony.Id && p.PatchMethod == entry.Patch);
            if (!found)
            {
                unverified.Add(entry.Name);
            }
        }
        return unverified;
    }

    /// <summary>Remove every patch this Harmony instance owns on the two targets.
    /// Returns true when the feature left no owned entry behind. Other owners are
    /// never touched because Unpatch filters by the owner id.</summary>
    private static bool UnpatchOwned(Harmony harmony)
    {
        bool clean = true;
        foreach (MethodBase target in OwnedTargets())
        {
            try
            {
                Patches? before = Harmony.GetPatchInfo(target);
                if (before == null || !before.Owners.Contains(harmony.Id))
                {
                    continue; // nothing of ours on this target
                }
                harmony.Unpatch(target, HarmonyPatchType.All, harmony.Id);
            }
            catch (Exception e)
            {
                clean = false;
                Bootstrap.Log.Error($"TransformBatchDedup: cleanup on {target.DeclaringType?.Name}.{target.Name} failed: {e.Message}");
            }
        }
        foreach (MethodBase target in OwnedTargets())
        {
            try
            {
                Patches? info = Harmony.GetPatchInfo(target);
                if (info != null && info.Owners.Contains(harmony.Id))
                {
                    clean = false;
                }
            }
            catch (Exception e)
            {
                clean = false;
                Bootstrap.Log.Error($"TransformBatchDedup: cleanup verification on {target.Name} failed: {e.Message}");
            }
        }
        return clean;
    }

    private static IEnumerable<MethodBase> OwnedTargets()
    {
        MethodInfo? transform = AccessTools.Method(typeof(CardCmd), nameof(CardCmd.Transform),
            new[] { typeof(IEnumerable<CardTransformation>), typeof(Rng), typeof(CardPreviewStyle) });
        MethodInfo? createRandom = AccessTools.Method(typeof(CardFactory), nameof(CardFactory.CreateRandomCardForTransform),
            new[] { typeof(CardModel), typeof(bool), typeof(Rng) });
        if (transform != null)
        {
            yield return transform;
        }
        if (createRandom != null)
        {
            yield return createRandom;
        }
    }

    private static void SetStatus(ChaosBridgePatchStatus status, string detail)
    {
        _status = status;
        _statusDetail = detail;
    }

    private static void BatchBegin()
    {
        // Depth-counted instead of the old "keep the outermost set" assumption
        // (second-round review, 2026-09-13): a nested BatchEnd used to null the
        // OUTER batch's exclusion set unconditionally. Counting depth keeps the
        // outermost set alive until the OUTERMOST end.
        //
        // Batch-scoped (replace) semantics (D02): the outermost Begin always starts a
        // FRESH set, so no exclusion can leak from an aborted earlier batch into the
        // next one. Nested Begin keeps the enclosing set (same batch semantics).
        _batchDepth++;
        if (_batchDepth == 1)
        {
            ActiveBatchExclusions = new HashSet<string>();
        }
        else
        {
            ActiveBatchExclusions ??= new HashSet<string>();
        }
    }

    private static void BatchEnd(Exception? __exception)
    {
        if (_batchDepth > 0)
        {
            _batchDepth--;
        }
        if (_batchDepth == 0)
        {
            ActiveBatchExclusions = null;
        }
        if (__exception != null)
        {
            Bootstrap.Log.Error("TransformBatchDedup: transform batch threw: " + __exception.Message);
        }
    }

    /// <summary>
    /// Legacy gate-mount sentinel (D05). Bootstrap.TransformBatchGate.TryMount resolves
    /// this method by name and hangs its void AllowCallback prefix here. D02 deliberately
    /// does NOT mount this method on CardFactory.CreateRandomCardForTransform anymore:
    /// when an external void prefix skips a bool-returning prefix, Harmony falls back to
    /// default(false), which would skip the vanilla method and return a null card. The
    /// real target prefix is <see cref="DedupSampleGuarded"/>.
    /// </summary>
    private static bool DedupSample(CardModel original, bool isInCombat, Rng rng, ref CardModel? __result)
    {
        // Thin forwarder so a direct (non-Harmony) call still behaves like the guarded
        // prefix. It is never mounted on the game method.
        return DedupSampleGuarded(original, isInCombat, rng, ref __result);
    }

    /// <summary>
    /// The prefix actually mounted on CardFactory.CreateRandomCardForTransform.
    ///
    /// Harmony contract (0Harmony 2.4.2.0): a bool prefix returning false writes false
    /// into the original wrapper runOriginal local and skips the original method; the
    /// ref __result then carries the replacement. A void prefix cannot express "skip
    /// this bool prefix but still run the original", so the run gate lives here instead
    /// of in a separate callback that skips this method.
    ///
    /// Gate closed (no AutoAnthony run, master/transform group off, AutoAnthony not
    /// loaded): return true and write nothing -> the original vanilla method runs.
    /// Gate open: batch-scoped without-replacement sampling; false + __result when a
    /// replacement is produced, true when there is no active batch or the pool is
    /// exhausted (duplicate is better than a broken transform).
    /// </summary>
    private static bool DedupSampleGuarded(CardModel original, bool isInCombat, Rng rng, ref CardModel? __result)
    {
        if (!AutoAnthonyInterop.RawIsRunActive || !ChaosBridgeConfig.IsTransformBatchDedupEnabledForCurrentRun)
        {
            return true; // explicit pass-through: vanilla sampling, original method runs
        }

        var excluded = ActiveBatchExclusions;
        if (excluded == null || excluded.Count == 0)
        {
            return true; // no batch (foreign caller) or empty batch: run vanilla
        }

        IEnumerable<CardModel> options = CardFactory.GetDefaultTransformationOptions(original, isInCombat);
        CardModel[] filtered = options.Where(c => !excluded.Contains(c.Id.Entry)).ToArray();
        if (filtered.Length == 0)
        {
            // Pool exhausted by exclusions: fall back to vanilla behavior rather
            // than throwing - a duplicate is better than a broken transform.
            return true;
        }

        CardModel picked = rng.NextItem(filtered);
        excluded.Add(picked.Id.Entry);
        __result = original.CardScope.CreateCard(picked, original.Owner);
        return false; // skip original
    }

    /// <summary>
    /// COLD-START FIX (astra-advice item 9, 2026-09-12): the exclusion set starts
    /// EMPTY, and the old code only filtered when it was NON-empty - so the first
    /// sample of every batch ran vanilla and nothing recorded its result, the set
    /// stayed empty forever, and dedup never activated (probe: 12 calls, set empty
    /// every time). This postfix records EVERY CreateRandomCardForTransform result
    /// into the active batch set: the first sample seeds the exclusions, and the
    /// dedup prefix engages from the second sample onward. Recording is a no-op
    /// outside a batch and idempotent for cards the prefix already added.
    /// </summary>
    private static void RecordResult(CardModel? __result)
    {
        if (__result?.Id != null && ActiveBatchExclusions != null)
        {
            ActiveBatchExclusions.Add(__result.Id.Entry);
        }
    }
}

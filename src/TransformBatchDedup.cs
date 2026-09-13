using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;

namespace ChaosBridge;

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
/// </summary>
internal static class TransformBatchDedup
{
    private static bool _applied;

    [ThreadStatic]
    internal static HashSet<string>? ActiveBatchExclusions;

    internal static void Apply(Harmony harmony)
    {
        if (_applied)
        {
            return;
        }
        _applied = true;

        var transform = AccessTools.Method(typeof(CardCmd), nameof(CardCmd.Transform),
            new[] { typeof(IEnumerable<CardTransformation>), typeof(Rng), typeof(CardPreviewStyle) });
        var createRandom = AccessTools.Method(typeof(CardFactory), nameof(CardFactory.CreateRandomCardForTransform),
            new[] { typeof(CardModel), typeof(bool), typeof(Rng) });

        harmony.Patch(transform,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(TransformBatchDedup), nameof(BatchBegin))));
        harmony.Patch(transform,
            finalizer: new HarmonyMethod(AccessTools.Method(typeof(TransformBatchDedup), nameof(BatchEnd))));
        harmony.Patch(createRandom,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(TransformBatchDedup), nameof(DedupSample))));
        harmony.Patch(createRandom,
            postfix: new HarmonyMethod(AccessTools.Method(typeof(TransformBatchDedup), nameof(RecordResult))));

        Bootstrap.Log.Info("TransformBatchDedup: transform batches are now without replacement.");
    }

    private static int _batchDepth;

    private static void BatchBegin()
    {
        // Depth-counted instead of the old "keep the outermost set" assumption
        // (second-round review, 2026-09-13): a nested BatchEnd used to null the
        // OUTER batch's exclusion set unconditionally. Counting depth keeps the
        // outermost set alive until the OUTERMOST end.
        _batchDepth++;
        ActiveBatchExclusions ??= new HashSet<string>();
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
    /// Reimplements CardFactory.CreateRandomCardForTransform(original, isInCombat, rng)
    /// with the batch exclusion applied. Runs only while a batch is active.
    /// </summary>
    private static bool DedupSample(CardModel original, bool isInCombat, Rng rng, ref CardModel? __result)
    {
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

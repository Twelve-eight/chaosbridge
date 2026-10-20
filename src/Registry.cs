using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;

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
/// Scan state contract (r2):
///   - A scan commits ONLY after it completes. `_scanned` is never set before the
///     work: a throwing ModelDb read leaves the registry unscanned and retryable.
///   - A scan is one-shot-serialized by ScanGate; re-entrant EnsureScanned calls on
///     the same thread do not start a second pass.
///   - Every getter transition is recorded as a full previous-state plan BEFORE the
///     getter is touched. A failed pass removes exactly the owned prefixes it may
///     have left (both possible mode prefixes) and restores the previous owned
///     prefix and side-table target, then verifies the restored state.
///   - Native pools are captured only between "no owned prefix is mounted" and the
///     new mount (P1 S7). A getter that cannot prove a clean capture window fails the
///     pass instead of writing a redirected pool into the audit.
///   - Decisions are committed only for the whole pass; a failed pass leaves the
///     previous registration tables in force and is retried on the next From.
///   - An empty character table is Failed (content DB not ready), not a success.
/// </summary>
internal static class Registry
{
    internal static readonly ConcurrentDictionary<Type, string> RegisteredCharacters = new();
    internal static readonly ConcurrentDictionary<string, Type> EntryToCharacter = new();

    // Per-character pool mode of the current registration, and the exact latched
    // snapshot the committed registration tables were built for. A later run whose
    // latched snapshot differs rebuilds the affected characters (Off removes,
    // Native<->redirect swaps the owned getter prefix) instead of keeping the
    // process-lifetime first-scan decisions.
    private static readonly ConcurrentDictionary<Type, PoolMode> RegisteredModes = new();
    // Committed getter -> redirect mode map. This is the single behavioral source
    // for PoolAssignment prefixes: a prefix redirects only while its getter is
    // committed to the matching mode here. A stale/left-over physical prefix whose
    // getter is not committed (or is committed to another mode) is therefore inert
    // and resolves the native pool - the registry can never be split from behavior
    // by a failed unpatch or a crashed transaction.
    private static readonly ConcurrentDictionary<MethodBase, PoolMode> RegisteredGetterModes = new();
    // Active type -> getter, used to remove the matching getter-map entry when a
    // character leaves the registry.
    private static readonly ConcurrentDictionary<Type, MethodInfo> RegisteredGetters = new();
    private static ChaosBridgeConfig.RunSettings? _generationSettings;

    private static readonly HashSet<Type> EngineCharacters =
    [
        typeof(MegaCrit.Sts2.Core.Models.Characters.Ironclad),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Silent),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Defect),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Necrobinder),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Regent),
    ];

    // Every mode whose prefix can be mounted on a CardPool getter. Probing in this
    // order makes the previous-state record deterministic.
    private static readonly PoolMode[] RedirectModes =
    [
        PoolMode.Colorless,
        PoolMode.Ironclad,
        PoolMode.Silent,
        PoolMode.Defect,
        PoolMode.Necrobinder,
        PoolMode.Regent,
    ];

    private static readonly object ScanGate = new();
    private static bool _scanning;
    private static bool _scanned;
    private static ChaosBridgePatchStatus _scanStatus = ChaosBridgePatchStatus.NotAttempted;
    private static string _scanDetail = "not attempted";
    private static int _pendingFailures;

    internal static ChaosBridgePatchStatus ScanStatus => _scanStatus;
    internal static string ScanDetail => _scanDetail;
    internal static int RegisteredCount => RegisteredCharacters.Count;
    internal static int PendingFailureCount => Volatile.Read(ref _pendingFailures);

    private static int _getterMapProbeErrors;

    /// <summary>True only when the committed getter-mode map says this exact getter
    /// is currently committed to <paramref name="mode"/>. Prefix callbacks use this
    /// as their behavioral gate, so a residual physical prefix can never redirect a
    /// pool that the committed registry does not claim. Probe failures are reported
    /// and return false (native pass-through, fail closed).</summary>
    internal static bool IsRedirectActiveFor(MethodBase getter, PoolMode mode)
    {
        try
        {
            return RegisteredGetterModes.TryGetValue(getter, out PoolMode committed) && committed == mode;
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref _getterMapProbeErrors) <= 3)
            {
                Bootstrap.Log.Error($"ChaosBridge: committed getter-mode probe failed ({e.Message}); redirect prefix passes through to the native pool (fail closed).");
            }
            return false;
        }
    }

    /// <summary>Committed redirect mode for a getter, or false when the getter is not
    /// committed to any redirect (Native/Off/unknown). Used by the shared Chaos
    /// prefix to resolve the pool type from committed state instead of a side table,
    /// keeping behavior and registry in lockstep.</summary>
    internal static bool TryGetCommittedRedirectMode(MethodBase getter, out PoolMode mode)
    {
        mode = PoolMode.Native;
        try
        {
            if (!RegisteredGetterModes.TryGetValue(getter, out PoolMode committed))
            {
                return false;
            }
            mode = committed;
            return committed != PoolMode.Native && committed != PoolMode.Off;
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref _getterMapProbeErrors) <= 3)
            {
                Bootstrap.Log.Error($"ChaosBridge: committed getter-mode probe failed ({e.Message}); redirect prefix passes through to the native pool (fail closed).");
            }
            return false;
        }
    }

    /// <summary>Scan once per latched run-settings snapshot; retryable while the last
    /// scan reported Partial/Failed. Returns the status of this call (or the latched
    /// Applied status when the same generation is already registered). A re-entrant
    /// call from inside a scan (same thread) never starts a second pass.</summary>
    internal static ChaosBridgePatchStatus EnsureScanned()
    {
        lock (ScanGate)
        {
            if (_scanning)
            {
                return _scanStatus == ChaosBridgePatchStatus.NotAttempted
                    ? ChaosBridgePatchStatus.Partial
                    : _scanStatus;
            }
            ChaosBridgeConfig.RunSettings settings = ChaosBridgeConfig.DecisionSettings;
            if (_scanned && _generationSettings == settings)
            {
                return _scanStatus;
            }
            return ScanAndRegisterLocked(reportChanges: true, Bootstrap.Bridge, settings);
        }
    }

    /// <summary>Retryable entry point used by tests/tools; the run-identity path goes
    /// through <see cref="EnsureScanned"/>.</summary>
    internal static ChaosBridgePatchStatus ScanAndRegister(bool reportChanges, Harmony? harmony)
    {
        lock (ScanGate)
        {
            if (_scanning)
            {
                return _scanStatus == ChaosBridgePatchStatus.NotAttempted
                    ? ChaosBridgePatchStatus.Partial
                    : _scanStatus;
            }
            return ScanAndRegisterLocked(reportChanges, harmony, ChaosBridgeConfig.DecisionSettings);
        }
    }

    /// <summary>Snapshot-explicit scan used by the run-identity rebuild. The snapshot
    /// is taken once by the caller so a concurrent config edit cannot change a
    /// decision halfway through the scan.</summary>
    internal static ChaosBridgePatchStatus ScanAndRegister(bool reportChanges, Harmony? harmony, ChaosBridgeConfig.RunSettings settings)
    {
        lock (ScanGate)
        {
            if (_scanning)
            {
                return _scanStatus == ChaosBridgePatchStatus.NotAttempted
                    ? ChaosBridgePatchStatus.Partial
                    : _scanStatus;
            }
            return ScanAndRegisterLocked(reportChanges, harmony, settings);
        }
    }

    /// <summary>
    /// Register every modded character (AllCharacters minus the engine five) for the
    /// latched run-settings snapshot. Per getter the pass is:
    ///   1. probe the exact live owned-prefix state (mode + side-table target);
    ///   2. remove the old owned prefix (if any) and prove no owned prefix remains;
    ///   3. capture the native pool in that proven-clean window (P1 S7);
    ///   4. mount the new prefix (if the mode needs one) and verify mode + side table;
    ///   5. record a rollback plan before any of the above mutates the getter.
    /// Tables are committed only after the whole pass succeeds; on failure every
    /// touched getter is rolled back to its recorded previous state and verified.
    /// </summary>
    private static ChaosBridgePatchStatus ScanAndRegisterLocked(bool reportChanges, Harmony? harmony, ChaosBridgeConfig.RunSettings settings)
    {
        _scanning = true;
        try
        {
            return ScanAndRegisterCore(reportChanges, harmony, settings);
        }
        finally
        {
            _scanning = false;
        }
    }

    private static ChaosBridgePatchStatus ScanAndRegisterCore(bool reportChanges, Harmony? harmony, ChaosBridgeConfig.RunSettings settings)
    {
        int failures = 0;
        int registered = 0;
        int removed = 0;
        int modeChanges = 0;
        int seenCharacters = 0;
        bool rebuild = _scanned && _generationSettings != settings;

        // Decisions for THIS pass. Tables are swapped only on success.
        Dictionary<Type, string> decisions = new();
        Dictionary<Type, PoolMode> modeDecisions = new();
        Dictionary<Type, MethodInfo> decisionGetters = new();
        // Exact previous getter states for every getter this pass mutates. Used to
        // restore the previous prefix + side table if the pass fails (P1 S5).
        List<GetterRollbackPlan> rollbackPlans = [];
        // Characters whose getter another bridge owns; their table entries are
        // dropped in the success-commit phase only.
        HashSet<Type> foreignTakeovers = [];
        List<(string Entry, CardPoolModel Pool)> audited = [];

        try
        {
            foreach (CharacterModel character in ModelDb.AllCharacters)
            {
                seenCharacters++;
                Type type = character.GetType();
                if (EngineCharacters.Contains(type))
                {
                    continue;
                }

                string entry;
                PoolMode mode;
                try
                {
                    entry = ModelDb.GetId(type).Entry;
                    mode = ChaosBridgeConfig.MappingFor(entry, settings);
                }
                catch (Exception e)
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} id/config resolution failed - will retry: {e.Message}");
                    continue;
                }

                if (mode == PoolMode.Off && !RegisteredCharacters.ContainsKey(type))
                {
                    continue; // was and stays excluded
                }

                MethodInfo? getter = AccessTools.PropertyGetter(type, nameof(CharacterModel.CardPool));
                if (getter == null)
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} has no CardPool getter - will retry.");
                    continue;
                }

                bool registeredBefore = RegisteredCharacters.ContainsKey(type);
                PoolMode previousMode = registeredBefore && RegisteredModes.TryGetValue(type, out PoolMode storedMode)
                    ? storedMode
                    : PoolMode.Off;

                // 1. Full previous state: which owned prefix (if any) is live right
                //    now, and which side-table target it maps to. A getter whose owned
                //    state cannot be proven is left untouched (fail closed).
                if (!TryProbeOwnedState(type, getter, out PoolMode? previousOwnedMode, out string previousDetail))
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} owned getter state is not provable ({previousDetail}) - leaving it untouched and retrying later.");
                    continue;
                }

                GetterRollbackPlan plan = new(getter, type, previousOwnedMode);
                bool planAdded = false;
                void EnsurePlan()
                {
                    if (!planAdded)
                    {
                        rollbackPlans.Add(plan);
                        planAdded = true;
                    }
                }

                // 2. Remove the old owned prefix BEFORE mounting anything new. This
                //    also opens the provable native-capture window for step 4.
                if (previousOwnedMode.HasValue)
                {
                    EnsurePlan();
                    if (harmony == null)
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} previous {previousOwnedMode.Value} prefix must be removed but the Harmony instance is not ready - will retry.");
                        continue;
                    }
                    if (!PoolAssignment.UnpatchAllOwned(harmony, getter))
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} previous {previousOwnedMode.Value} prefix could not be removed cleanly - will retry; transaction will roll back touched getters.");
                        continue;
                    }
                    if (PoolAssignment.HasOwnedRedirect(getter)
                        || PoolAssignment.TryGetRedirectTarget(getter, out _))
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} prefix/side-table residue survived a verified unmount - will retry with rollback.");
                        continue;
                    }
                }

                if (mode == PoolMode.Off)
                {
                    removed++;
                    continue; // no decision; the success commit drops the stale table entry
                }

                // 3. Foreign ownership must be resolved BEFORE the native capture:
                //    another bridge's prefix would make character.CardPool return a
                //    redirected pool, which must never be audited as native.
                if (PoolAssignment.HasForeignOwner(getter, out bool foreignProbeFailed))
                {
                    if (registeredBefore)
                    {
                        foreignTakeovers.Add(type);
                    }
                    if (reportChanges)
                    {
                        Bootstrap.Log.Info($"ChaosBridge: {type.Name} CardPool already patched by another bridge - deferring.");
                    }
                    continue;
                }
                if (foreignProbeFailed)
                {
                    failures++;
                    Bootstrap.Log.Error($"ChaosBridge: {type.Name} CardPool owner probe failed - deferring for this pass and retrying.");
                    continue;
                }

                // 4. Native capture: no owned prefix and no foreign prefix is mounted
                //    on this getter right now, so the getter returns the character's
                //    own pool. If anything cannot be proven, fail this character
                //    (never audit a redirected pool as native) and let the rollback
                //    plan restore the previous prefix.
                if (!TryCaptureNativePool(character, getter, out CardPoolModel? nativePool))
                {
                    failures++;
                    continue;
                }
                audited.Add((entry, nativePool!));

                // 5. Mount the new prefix and verify mode + side table together. The
                //    getter must be clean here (no prior owned prefix was recorded and
                //    nothing was mounted above); an unexpected owned prefix means the
                //    live Harmony table drifted away from the registry state, so fail
                //    this character rather than stacking a second prefix.
                if (mode != PoolMode.Native)
                {
                    if (PoolAssignment.HasOwnedRedirect(getter))
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} getter unexpectedly already carries an owned prefix while the recorded previous state was clean - refusing to stack; will retry.");
                        continue;
                    }
                    EnsurePlan();
                    if (harmony == null)
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} needs a getter patch but the Harmony instance is not ready - will retry.");
                        continue;
                    }
                    if (!PoolAssignment.IsOwnedPrefixMounted(getter, mode))
                    {
                        ChaosBridgePatchStatus getterStatus = PoolAssignment.PatchGetter(harmony, getter, mode);
                        if (getterStatus != ChaosBridgePatchStatus.Applied)
                        {
                            failures++;
                            Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} getter patch result {getterStatus} - will retry.");
                            continue;
                        }
                    }
                    if (!PoolAssignment.MatchesRedirectTarget(getter, mode))
                    {
                        failures++;
                        Bootstrap.Log.Error($"ChaosBridge: {type.Name} pool mode {mode} post-mount verification failed (prefix or side table drifted) - will retry.");
                        continue;
                    }
                }

                decisions[type] = entry;
                modeDecisions[type] = mode;
                decisionGetters[type] = getter;
                if (previousMode != mode)
                {
                    modeChanges++;
                    if (reportChanges)
                    {
                        Bootstrap.Log.Info($"ChaosBridge: {type.Name} ({entry}) pool mode {previousMode} -> {mode.ToString().ToUpperInvariant()}.");
                    }
                }
                else
                {
                    registered++;
                }
            }
        }
        catch (Exception e)
        {
            failures++;
            Bootstrap.Log.Error($"ChaosBridge scan failed - will retry: {e.Message}");
        }

        // An empty character table means the content DB was not ready yet - not a
        // success.
        if (seenCharacters == 0 && failures == 0)
        {
            failures++;
            Bootstrap.Log.Error("ChaosBridge: character table is empty - content DB not ready; will retry.");
        }

        bool committed = failures == 0;
        if (committed)
        {
            if (!TryCommitRegistration(rebuild, decisions, modeDecisions, decisionGetters, foreignTakeovers, out string commitError))
            {
                failures++;
                committed = false;
                // The previous tables may or may not have been restored; do not risk
                // a registry/behavior split. Clear every committed decision so all
                // residual physical prefixes become inert (native pass-through).
                EnterFailClosedState($"registration table commit failed ({commitError}) - rolling back getter transaction");
            }
        }

        if (committed)
        {
            _scanned = true;
            _generationSettings = settings;
            SetScanStatus(ChaosBridgePatchStatus.Applied,
                $"scanned; {decisions.Count} active, {registered} unchanged, {modeChanges} mode changes, {removed} removed, {RegisteredCharacters.Count} total", 0);
        }
        else
        {
            // Roll back every touched getter to its recorded previous state and
            // verify both the prefix and the side table. The committed tables were
            // never mutated by this pass, so a verified rollback restores the exact
            // pre-pass registry/behavior pair. A failed rollback would leave the
            // live prefixes out of sync with those tables, so in that case the
            // registry is cleared to fail closed: every residual prefix is then
            // inert (its gate reads the committed map) and passes through native.
            RollbackGetters(harmony, rollbackPlans, out int rollbackFailures);
            if (rollbackFailures > 0)
            {
                EnterFailClosedState($"scan rollback incomplete ({rollbackFailures}/{rollbackPlans.Count})");
            }
            string rollbackDetail = rollbackFailures == 0
                ? $"{rollbackPlans.Count} touched getter(s) rolled back and verified"
                : $"rollback incomplete ({rollbackFailures}/{rollbackPlans.Count})";
            SetScanStatus(ChaosBridgePatchStatus.Partial, $"{failures} pending failures; {rollbackDetail}; will retry", failures);
        }

        if (reportChanges || failures > 0)
        {
            Bootstrap.Log.Info($"ChaosBridge: registry scan {_scanStatus} ({_scanDetail}).");
        }
        // The audit is informational evidence about native pools; run it only on a
        // committed pass so a failed/rolled-back capture can never masquerade as a
        // clean audit result.
        if (committed)
        {
            AuditSharedCardIds(audited);
        }
        return _scanStatus;
    }

    /// <summary>
    /// Probe the exact live owned-prefix state of a getter. Returns true with
    /// <paramref name="ownedMode"/> null when no owned prefix is mounted, or with the
    /// verified redirect mode when exactly one owned prefix + side-table target match.
    /// Returns false when an owned prefix exists but cannot be matched to a known mode
    /// (fail closed: the caller must not touch that getter).
    /// </summary>
    private static bool TryProbeOwnedState(Type characterType, MethodInfo getter, out PoolMode? ownedMode, out string detail)
    {
        ownedMode = null;
        detail = "clean (no owned prefix)";
        if (!PoolAssignment.HasOwnedRedirect(getter))
        {
            return true;
        }
        foreach (PoolMode mode in RedirectModes)
        {
            if (PoolAssignment.MatchesRedirectTarget(getter, mode))
            {
                // The committed getter map is the behavioral gate of the mounted
                // prefix. A physical-owned mode that disagrees with a non-empty
                // committed entry is a split state; refuse to touch it so a later
                // pass can clean it up without ever redirecting the wrong pool.
                if (Registry.TryGetCommittedRedirectMode(getter, out PoolMode committed) && committed != mode)
                {
                    detail = $"owned {mode} prefix disagrees with committed mode {committed}";
                    Bootstrap.Log.Error($"ChaosBridge: {characterType.Name} owned prefix {mode} disagrees with committed mode {committed} - refusing to transition it (fail closed).");
                    return false;
                }
                ownedMode = mode;
                detail = $"owned {mode} redirect verified";
                return true;
            }
        }
        detail = "an owned prefix is mounted but no known mode/side-table target matches";
        Bootstrap.Log.Error($"ChaosBridge: {characterType.Name} owned prefix does not match any known redirect target; refusing to transition it (fail closed).");
        return false;
    }

    /// <summary>
    /// Read the character's native pool under a proven no-owned-prefix invariant. The
    /// caller has already removed the old prefix and verified the removal; this method
    /// re-checks before and refuses to read if an owned prefix is present, so a
    /// redirected pool can never be recorded as the audit's native pool (P1 S7).
    /// </summary>
    private static bool TryCaptureNativePool(CharacterModel character, MethodInfo getter, out CardPoolModel? pool)
    {
        pool = null;
        if (PoolAssignment.HasOwnedRedirect(getter))
        {
            Bootstrap.Log.Error($"ChaosBridge: {character.GetType().Name} native capture refused - an owned prefix is still mounted; no audit record written for this pass.");
            return false;
        }
        try
        {
            CardPoolModel native = character.CardPool;
            _ = native.AllCards.Count(); // materialize the pool's own caches before auditing
            pool = native;
            return true;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: {character.GetType().Name} native pool unreadable for audit: {e.Message}");
            return false;
        }
    }

    /// <summary>Commit the new registration tables. The previous table contents are
    /// snapshotted first so a throwing commit restores them instead of leaving a
    /// half-updated registry; the caller then rolls back the getter transaction.</summary>
    private static bool TryCommitRegistration(
        bool rebuild,
        Dictionary<Type, string> decisions,
        Dictionary<Type, PoolMode> modeDecisions,
        Dictionary<Type, MethodInfo> decisionGetters,
        HashSet<Type> foreignTakeovers,
        out string error)
    {
        error = string.Empty;
        Dictionary<Type, string> priorRegistered = RegisteredCharacters.ToDictionary(kv => kv.Key, kv => kv.Value);
        Dictionary<string, Type> priorEntry = EntryToCharacter.ToDictionary(kv => kv.Key, kv => kv.Value);
        Dictionary<Type, PoolMode> priorModes = RegisteredModes.ToDictionary(kv => kv.Key, kv => kv.Value);
        Dictionary<MethodBase, PoolMode> priorGetterModes = RegisteredGetterModes.ToDictionary(kv => kv.Key, kv => kv.Value);
        Dictionary<Type, MethodInfo> priorGetters = RegisteredGetters.ToDictionary(kv => kv.Key, kv => kv.Value);
        try
        {
            foreach (Type takenOver in foreignTakeovers)
            {
                Unregister(takenOver);
            }
            if (rebuild)
            {
                // Drop entries that are no longer part of the new active set.
                foreach (Type stale in RegisteredCharacters.Keys.Where(t => !decisions.ContainsKey(t)).ToArray())
                {
                    Unregister(stale);
                }
            }
            foreach (KeyValuePair<Type, string> pair in decisions)
            {
                RegisteredCharacters[pair.Key] = pair.Value;
                EntryToCharacter[pair.Value] = pair.Key;
                RegisteredModes[pair.Key] = modeDecisions[pair.Key];
                // Keep the committed getter map in lockstep: any getter whose entry
                // changes identity or mode is re-pointed before behavior can read it.
                if (RegisteredGetters.TryGetValue(pair.Key, out MethodInfo? previousGetter)
                    && previousGetter != decisionGetters[pair.Key])
                {
                    RegisteredGetterModes.TryRemove(previousGetter, out _);
                }
                RegisteredGetters[pair.Key] = decisionGetters[pair.Key];
                RegisteredGetterModes[decisionGetters[pair.Key]] = modeDecisions[pair.Key];
            }
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            try
            {
                RestoreTable(RegisteredCharacters, priorRegistered);
                RestoreTable(EntryToCharacter, priorEntry);
                RestoreTable(RegisteredModes, priorModes);
                RestoreTable(RegisteredGetterModes, priorGetterModes);
                RestoreTable(RegisteredGetters, priorGetters);
            }
            catch (Exception restoreError)
            {
                error += $" (table restore failed: {restoreError.Message})";
            }
            return false;
        }
    }

    /// <summary>
    /// Fail-closed teardown for a registry transaction that could not commit or
    /// roll back: clear every committed decision so all physical redirect prefixes
    /// become inert (their gate reads the committed getter map and passes through to
    /// the native pool). Tables are cleared, never half-updated.</summary>
    private static void EnterFailClosedState(string reason)
    {
        try
        {
            RegisteredCharacters.Clear();
            EntryToCharacter.Clear();
            RegisteredModes.Clear();
            RegisteredGetterModes.Clear();
            RegisteredGetters.Clear();
            _scanned = false;
            _generationSettings = null;
            Bootstrap.Log.Error($"ChaosBridge: registry entered fail-closed state ({reason}); all redirect prefixes now pass through as native until a clean scan commits.");
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: registry fail-closed teardown failed: {e.Message}");
        }
    }

    private static void RestoreTable<TKey, TValue>(ConcurrentDictionary<TKey, TValue> target, Dictionary<TKey, TValue> snapshot)
        where TKey : notnull
    {
        target.Clear();
        foreach (KeyValuePair<TKey, TValue> pair in snapshot)
        {
            target[pair.Key] = pair.Value;
        }
    }

    /// <summary>Restore every getter mutated by a failed pass to its recorded previous
    /// state: remove both possible owned prefixes, then re-mount the exact previous
    /// redirect (if one was verified live) and verify prefix + side table. A getter
    /// whose previous state was clean must end with no owned prefix and no side-table
    /// entry. Every unresolved case is logged; the pass stays Partial and retryable.</summary>
    private static void RollbackGetters(Harmony? harmony, List<GetterRollbackPlan> plans, out int failed)
    {
        failed = 0;
        if (plans.Count == 0)
        {
            return;
        }
        if (harmony == null)
        {
            failed = plans.Count;
            Bootstrap.Log.Error($"ChaosBridge: {plans.Count} getter transition(s) cannot be rolled back because the Harmony instance is not ready.");
            return;
        }

        foreach (GetterRollbackPlan plan in plans)
        {
            string name = plan.Getter.DeclaringType?.Name ?? plan.Getter.Name;
            try
            {
                if (!PoolAssignment.UnpatchAllOwned(harmony, plan.Getter))
                {
                    failed++;
                    Bootstrap.Log.Error($"ChaosBridge: rollback could not remove the owned prefix on {name}; getter state needs investigation.");
                    continue;
                }
                if (plan.PreviousOwnedMode is PoolMode previous)
                {
                    ChaosBridgePatchStatus restored = PoolAssignment.PatchGetter(harmony, plan.Getter, previous);
                    if (restored != ChaosBridgePatchStatus.Applied
                        || !PoolAssignment.MatchesRedirectTarget(plan.Getter, previous))
                    {
                        failed++;
                        Bootstrap.Log.Error($"ChaosBridge: rollback could not restore the previous {previous} redirect on {name} (patch result {restored}); state needs investigation.");
                    }
                }
                else if (PoolAssignment.HasOwnedRedirect(plan.Getter)
                    || PoolAssignment.TryGetRedirectTarget(plan.Getter, out _))
                {
                    failed++;
                    Bootstrap.Log.Error($"ChaosBridge: rollback left a prefix or side-table entry on {name} although the previous state was clean.");
                }
            }
            catch (Exception e)
            {
                failed++;
                Bootstrap.Log.Error($"ChaosBridge: rollback of {name} pool getter threw: {e.Message}");
            }
        }

        if (failed == 0)
        {
            Bootstrap.Log.Info($"ChaosBridge: registry transaction rolled back {plans.Count} getter(s); previous prefix and side-table state verified.");
        }
        else
        {
            Bootstrap.Log.Error($"ChaosBridge: registry transaction rollback incomplete ({failed}/{plans.Count}); the bridge stays failed closed until the next scan.");
        }
    }

    /// <summary>Remove a character from the registration tables when the new latched
    /// snapshot maps it to Off or another bridge took the getter. The caller has
    /// already removed any owned getter prefix.</summary>
    private static void Unregister(Type type)
    {
        if (RegisteredCharacters.TryRemove(type, out string? entry))
        {
            EntryToCharacter.TryRemove(entry, out _);
        }
        RegisteredModes.TryRemove(type, out _);
        if (RegisteredGetters.TryRemove(type, out MethodInfo? getter))
        {
            RegisteredGetterModes.TryRemove(getter, out _);
        }
    }

    /// <summary>
    /// Rule C (DEVELOP.md section 4.3): duplicate card ids across pools are legal in
    /// the engine but resolve first-wins during CardModel.Pool's ID scan. This audit
    /// reports every shared id between modded native pools and the full engine pool
    /// set - the five engine character pools plus the seven EngineSharedPoolOrder
    /// pools (Colorless, Curse, Deprecated, Event, Quest, Status, Token; see
    /// PoolOrder.EngineSharedPoolOrder and DEVELOP.md 2.2/4.3) - naming the winner
    /// per rule B. Informational only: it reads pools and writes log lines, never
    /// changes content, order, or tables.
    /// </summary>
    private static void AuditSharedCardIds(List<(string Entry, CardPoolModel Pool)> audited)
    {
        if (audited.Count == 0)
        {
            return;
        }
        try
        {
            int moddedCount = audited.Count;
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

            TryAddEngine("IroncladCardPool", () => ModelDb.CardPool<IroncladCardPool>());
            TryAddEngine("SilentCardPool", () => ModelDb.CardPool<SilentCardPool>());
            TryAddEngine("DefectCardPool", () => ModelDb.CardPool<DefectCardPool>());
            TryAddEngine("NecrobinderCardPool", () => ModelDb.CardPool<NecrobinderCardPool>());
            TryAddEngine("RegentCardPool", () => ModelDb.CardPool<RegentCardPool>());
            TryAddEngine("ColorlessCardPool", () => ModelDb.CardPool<ColorlessCardPool>());
            TryAddEngine("CurseCardPool", () => ModelDb.CardPool<CurseCardPool>());
            TryAddEngine("DeprecatedCardPool", () => ModelDb.CardPool<DeprecatedCardPool>());
            TryAddEngine("EventCardPool", () => ModelDb.CardPool<EventCardPool>());
            TryAddEngine("QuestCardPool", () => ModelDb.CardPool<QuestCardPool>());
            TryAddEngine("StatusCardPool", () => ModelDb.CardPool<StatusCardPool>());
            TryAddEngine("TokenCardPool", () => ModelDb.CardPool<TokenCardPool>());

            List<string> findings = [];
            int totalShared = 0;
            for (int i = 0; i < pools.Count; i++)
            {
                for (int j = i + 1; j < pools.Count; j++)
                {
                    // Engine-vs-engine pairs are not part of rule C; every finding
                    // must involve at least one modded native pool.
                    if (i >= moddedCount && j >= moddedCount)
                    {
                        continue;
                    }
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
                Bootstrap.Log.Info($"ChaosBridge: shared-card audit: clean ({moddedCount} modded native pools vs engine + all 7 shared pools, no shared ids)");
                return;
            }
            Bootstrap.Log.Info($"ChaosBridge: shared-card audit: {totalShared} shared ids across {moddedCount} modded native pools (engine 5 + shared 7 coverage; deterministic order applied)");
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

    /// <summary>Exact previous state of one getter, recorded before the pass mutates
    /// it: null PreviousOwnedMode = the getter had no owned ChaosBridge prefix (and,
    /// when verified, no side-table entry).</summary>
    private readonly record struct GetterRollbackPlan(MethodInfo Getter, Type CharacterType, PoolMode? PreviousOwnedMode);
}
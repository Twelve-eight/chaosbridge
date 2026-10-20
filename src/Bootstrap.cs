using System.Reflection;
using BaseLib.Config;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;

namespace ChaosBridge;

/// <summary>
/// ChaosBridge bootstrap and AutoAnthony compatibility hooks.
///
/// The default v0.2 behavior remains enabled. The master switch and behavior groups
/// are checked before any optional patch is mounted. AutoAnthony dependent behavior is
/// also gated by the raw AutoAnthony run state; the transform callback gate prevents
/// D02's already-mounted callbacks from changing non-chaos vanilla transforms.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class Bootstrap
{
    public const string ModId = "ChaosBridge";

    internal static Logger Log { get; } = new(ModId, LogType.Generic);

    private static Harmony? _harmony;
    private static ChaosBridgeConfig? _config;
    private static bool _hooked;
    private static bool _transformGateMounted;

    /// <summary>Registry patches non-Native pool getters through this.</summary>
    internal static Harmony? Bridge => _harmony;

    public static void Initialize()
    {
        _config = new ChaosBridgeConfig();
        _config.ConfigChanged += OnConfigChanged;
        // BaseLib's restore-defaults path fires OnConfigReloaded only, so subscribe to
        // both events; the handler is idempotent.
        _config.OnConfigReloaded += OnConfigReloaded;
        ModConfigRegistry.Register(ModId, _config);

        // Reliable pre-run snapshot. The mod initializer runs before any run can be
        // active, so this observation + capture fixes the first run's identity to the
        // on-disk config. Later mid-run edits are refused by NotifySettingsChanged
        // (which observes the raw state first) and only re-captured at the run-end
        // edge in ChaosBridgeConfig.ObserveRunState.
        _ = AutoAnthonyInterop.RawIsRunActive;
        ChaosBridgeConfig.PrepareRunSettings();
        // A run may be abandoned without any config edit, so reconcile global behavior
        // groups on the raw run-end edge as well.
        ChaosBridgeConfig.RunEnded += OnRunEnded;

        _harmony = new Harmony(ModId);

        // Pool ordering is an independent global behavior group and has no
        // AutoAnthony dependency. It is mounted only when enabled at bootstrap.
        if (ChaosBridgeConfig.IsDeterministicPoolOrderEnabled)
        {
            PoolOrder.Apply(_harmony);
        }
        else
        {
            Log.Info("ChaosBridge: deterministic pool order disabled by config.");
        }

        TryApply();
        TryApplyTransformBatchDedup();
        EnsureAssemblyLoadWatch();
    }

    internal static bool HookApplied { get; private set; }

    private static void OnConfigChanged(object? sender, EventArgs e)
    {
        try
        {
            // Observe the raw run state BEFORE the settings-UI change is considered:
            // while a run is active the pending snapshot must stay frozen, so this
            // edit can only ever affect the next run.
            ChaosBridgeConfig.NotifySettingsChanged(AutoAnthonyInterop.RawIsRunActive);
            if (_harmony == null)
            {
                return;
            }

            // Pool order is a run-latched global group: during a run the edit is held
            // (ReconcileOutOfRunPoolOrder returns early), and the run-end edge applies
            // it. Out of run it is applied immediately.
            TryApply();
            TryApplyTransformBatchDedup();
            EnsureAssemblyLoadWatch();
            // Mid-run edits to the pool-order group are held by the run snapshot;
            // out of run they take effect immediately.
            ReconcileOutOfRunPoolOrder();
        }
        catch (Exception error)
        {
            Log.Error($"ChaosBridge config change handling failed: {error.Message}");
        }
    }

    private static void OnConfigReloaded()
    {
        try
        {
            // Restore-defaults reaches this path (it does not raise ConfigChanged), so
            // apply the same reconciliation here. NotifySettingsChangedIfIdle observes
            // the raw AutoAnthony run state first and refreshes the pending pre-run
            // snapshot out of run; the pool-order reconciliation below then reads the
            // NEW snapshot instead of the previous pending one (P1 S6).
            ChaosBridgeConfig.NotifySettingsChangedIfIdle();
            if (_harmony == null)
            {
                return;
            }
            TryApply();
            TryApplyTransformBatchDedup();
            EnsureAssemblyLoadWatch();
            ReconcileOutOfRunPoolOrder();
        }
        catch (Exception error)
        {
            Log.Error($"ChaosBridge config reload handling failed: {error.Message}");
        }
    }

    private static void OnRunEnded()
    {
        try
        {
            if (_harmony != null)
            {
                PoolOrder.Reconcile(_harmony);
            }
        }
        catch (Exception error)
        {
            Log.Error($"ChaosBridge run-end reconciliation failed: {error.Message}");
        }
    }

    /// <summary>
    /// Reconcile the global pool-order group against the live config when no run is
    /// active. Deferred until the run-end edge, so an already materialized run is
    /// never re-ordered mid-run.
    /// </summary>
    private static void ReconcileOutOfRunPoolOrder()
    {
        if (_harmony == null || AutoAnthonyInterop.RawIsRunActive)
        {
            return;
        }
        if (ChaosBridgeConfig.IsDeterministicPoolOrderEnabled)
        {
            PoolOrder.Apply(_harmony);
        }
        else
        {
            PoolOrder.Disable(_harmony);
        }
    }

    private static void EnsureAssemblyLoadWatch()
    {
        if (_harmony == null || !ChaosBridgeConfig.EnableChaosBridge)
        {
            return;
        }
        bool needsAutoAnthony = ChaosBridgeConfig.EnableCharacterBridge
            || ChaosBridgeConfig.IsTransformBatchDedupEnabledForCurrentRun;
        if (!needsAutoAnthony || AutoAnthonyInterop.IsLoaded)
        {
            return;
        }
        if (!_hooked)
        {
            _hooked = true;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            Log.Info("ChaosBridge deferred - waiting for AutoAnthony to load.");
        }
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        try
        {
            if (string.Equals(args.LoadedAssembly.GetName().Name, AutoAnthonyInterop.AssemblyName, StringComparison.Ordinal))
            {
                AutoAnthonyInterop.InvalidateCaches();
            }
            if (_harmony != null)
            {
                // Pool order must track the config on every retry path (D09). During
                // a run the latched value wins; out of run the live value wins.
                PoolOrder.Reconcile(_harmony);
            }
            TryApply();
            TryApplyTransformBatchDedup();
            EnsureAssemblyLoadWatch();
        }
        catch (Exception e)
        {
            Log.Error($"ChaosBridge assembly-load hook failed: {e.Message}");
        }
    }

    internal static void TryApply()
    {
        if (_harmony == null)
        {
            return;
        }
        // Retry when the From bridge previously lost a foreign-ownership race and was
        // removed by the registry. FromPostfixes.Apply is mount-idempotent (it checks
        // its exact postfix method before patching), so a false HookApplied never
        // stacks duplicates; a true HookApplied short-circuits the common path.
        HookApplied = FromPostfixes.HasAllPostfixes();
        if (HookApplied)
        {
            return;
        }
        if (!ChaosBridgeConfig.IsCharacterBridgeEnabledForActivation || !AutoAnthonyInterop.IsLoaded)
        {
            return;
        }

        int patched = FromPostfixes.Apply(_harmony);
        if (patched == FromPostfixes.ExpectedHookCount && FromPostfixes.HasAllPostfixes())
        {
            HookApplied = true;
            Log.Info($"ChaosBridge active ({patched} From postfixes; characters register lazily at first run; pool identity uses the latched config).");
            return;
        }

        // A zero or partial result, or a post-mount probe disagreement, is
        // retryable. Do not claim a usable bridge.
        HookApplied = false;
        Log.Error($"ChaosBridge: AutoAnthony From bridge incomplete ({patched}/{FromPostfixes.ExpectedHookCount}); it remains disabled until all supported overloads are mounted.");
    }

    private static void TryApplyTransformBatchDedup()
    {
        if (_harmony == null || !ChaosBridgeConfig.IsTransformBatchDedupEnabledForCurrentRun || !AutoAnthonyInterop.IsLoaded)
        {
            return;
        }

        // Install the callback gate before D02 mounts its target patches. If the
        // callback methods drift, do not mount D02 at all; this is fail closed.
        if (!_transformGateMounted)
        {
            if (!TransformBatchGate.TryMount(_harmony))
            {
                Log.Error("ChaosBridge: transform callback gate could not be mounted; transform dedup remains inactive.");
                return;
            }
            _transformGateMounted = true;
        }

        TransformBatchDedup.Apply(_harmony);
        if (TransformBatchDedup.Status != ChaosBridgePatchStatus.Applied)
        {
            Log.Error($"ChaosBridge: transform dedup is not active ({TransformBatchDedup.Status}: {TransformBatchDedup.StatusDetail}).");
        }
    }

    /// <summary>
    /// D02 owns the transform target patches. This small companion gate is in D03's
    /// bootstrap write set because D02 must remain unchanged: its private callbacks
    /// are skipped unless the raw AutoAnthony run is active and the latched transform
    /// group is enabled. BatchEnd is deliberately not gated so cleanup always runs.
    /// </summary>
    private static class TransformBatchGate
    {
        private static readonly string[] CallbackNames = ["BatchBegin", "DedupSample", "RecordResult"];

        internal static bool TryMount(Harmony harmony)
        {
            List<MethodInfo> targets = [];
            foreach (string name in CallbackNames)
            {
                MethodInfo? target = AccessTools.Method(typeof(TransformBatchDedup), name);
                if (target == null)
                {
                    Log.Error($"ChaosBridge: TransformBatchDedup.{name} callback was not found; refusing to mount the transform feature.");
                    return false;
                }
                targets.Add(target);
            }

            MethodInfo? gate = AccessTools.Method(typeof(TransformBatchGate), nameof(AllowCallback));
            if (gate == null)
            {
                Log.Error("ChaosBridge: transform callback gate method was not found.");
                return false;
            }

            try
            {
                HarmonyMethod prefix = new(gate);
                foreach (MethodInfo target in targets)
                {
                    if (HasGate(target, gate))
                    {
                        continue;
                    }
                    harmony.Patch(target, prefix: prefix);
                    if (!HasGate(target, gate))
                    {
                        throw new InvalidOperationException($"gate verification failed for {target.Name}");
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                foreach (MethodInfo target in targets)
                {
                    try
                    {
                        harmony.Unpatch(target, HarmonyPatchType.Prefix, harmony.Id);
                    }
                    catch
                    {
                        // The caller remains fail closed because D02 is not mounted
                        // until this method returns true.
                    }
                }
                Log.Error($"ChaosBridge: transform callback gate mount failed: {e.Message}");
                return false;
            }
        }

        private static bool HasGate(MethodBase target, MethodInfo gate)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            return info?.Prefixes.Any(p => p.PatchMethod == gate) == true;
        }

        private static bool AllowCallback()
        {
            return AutoAnthonyInterop.RawIsRunActive && ChaosBridgeConfig.IsTransformBatchDedupEnabledForCurrentRun;
        }
    }
}

/// <summary>
/// Postfixes for AutoAnthony's internal ChaosCharacterMapping.From overloads.
/// All AutoAnthony types are reached reflectively; no AutoAnthony type appears in a
/// method signature or in the published assembly metadata.
/// </summary>
internal static class FromPostfixes
{
    internal const int ExpectedHookCount = 3;

    /// <summary>True when all three supported From overloads carry this feature's
    /// exact postfix with the ChaosBridge owner id. Probe failures report and return
    /// false so the caller retries instead of assuming a mount is present.</summary>
    internal static bool HasAllPostfixes()
    {
        try
        {
            Type? mappingType = AutoAnthonyInterop.ResolveType("AutoAnthony.Patches.ChaosCharacterMapping");
            if (mappingType == null)
            {
                return false;
            }
            int count = 0;
            foreach (MethodInfo from in SupportedFromMethods(mappingType))
            {
                string? postfixName = PostfixNameFor(from);
                MethodInfo? postfix = postfixName == null ? null : AccessTools.Method(typeof(FromPostfixes), postfixName);
                if (postfix != null && HasPostfix(from, postfix))
                {
                    count++;
                }
            }
            return count == ExpectedHookCount;
        }
        catch (Exception e)
        {
            Bootstrap.Log.Error($"ChaosBridge: From-postfix probe failed: {e.Message}");
            return false;
        }
    }

    private static IEnumerable<MethodInfo> SupportedFromMethods(Type mappingType)
    {
        return mappingType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "From"
                && m.GetParameters().Length == 1
                && PostfixNameFor(m) != null);
    }

    private static string? PostfixNameFor(MethodInfo from)
    {
        ParameterInfo[] ps = from.GetParameters();
        if (ps.Length != 1)
        {
            return null;
        }
        return ps[0].ParameterType.FullName switch
        {
            "MegaCrit.Sts2.Core.Models.CharacterModel" => nameof(FromCharacter),
            "MegaCrit.Sts2.Core.Saves.SerializableRun" => nameof(FromSave),
            "MegaCrit.Sts2.Core.Runs.RunHistory" => nameof(FromHistory),
            _ => null,
        };
    }

    internal static int Apply(Harmony harmony)
    {
        Type? mappingType = AutoAnthonyInterop.ResolveType("AutoAnthony.Patches.ChaosCharacterMapping");
        if (mappingType == null)
        {
            Bootstrap.Log.Error("ChaosBridge: ChaosCharacterMapping type not found - From not patched.");
            return 0;
        }

        int count = 0;
        foreach (MethodInfo from in SupportedFromMethods(mappingType))
        {
            string? postfixName = PostfixNameFor(from);
            MethodInfo? postfix = postfixName == null ? null : AccessTools.Method(typeof(FromPostfixes), postfixName);
            if (postfix == null)
            {
                Bootstrap.Log.Error($"ChaosBridge: postfix method {postfixName} was not found.");
                continue;
            }
            if (HasPostfix(from, postfix))
            {
                count++;
                continue;
            }
            try
            {
                harmony.Patch(from, postfix: new HarmonyMethod(postfix));
                if (HasPostfix(from, postfix))
                {
                    count++;
                }
                else
                {
                    Bootstrap.Log.Error($"ChaosBridge: patch From({from.GetParameters()[0].ParameterType.Name}) was not observable after mount.");
                }
            }
            catch (Exception e)
            {
                Bootstrap.Log.Error($"ChaosBridge: patch From({from.GetParameters()[0].ParameterType.Name}) failed: {e.Message}");
            }
        }
        return count;
    }

    private static bool HasPostfix(MethodBase target, MethodInfo postfix)
    {
        return Harmony.GetPatchInfo(target)?.Postfixes.Any(p => p.PatchMethod == postfix) == true;
    }

    private static void FromCharacter(CharacterModel character, ref object? __result)
    {
        if (__result != null || character == null)
        {
            return;
        }
        // First reliable raw observation before any run-identity decision. If this
        // run is already active, ObserveRunState latches the pre-run snapshot instead
        // of letting an edit from the unobserved window enter the current run.
        _ = AutoAnthonyInterop.RawIsRunActive;
        ChaosBridgeConfig.PrepareRunSettings();
        // TryApply may have been gated off earlier in the process (or when the
        // character group was off); the first From call is the retry point that
        // restores the From postfixes before they are needed for this run.
        Bootstrap.TryApply();
        if (!ChaosBridgeConfig.IsCharacterBridgeEnabledForActivation)
        {
            return;
        }
        Registry.EnsureScanned();
        if (Registry.RegisteredCharacters.ContainsKey(character.GetType()))
        {
            object? ironclad = AutoAnthonyInterop.IroncladGenChar;
            if (ironclad != null)
            {
                __result = ironclad;
                Bootstrap.Log.Info($"ChaosBridge: {character.GetType().Name} -> Ironclad activation carrier (pool identity uses the latched config).");
            }
        }
    }

    private static void FromSave(MegaCrit.Sts2.Core.Saves.SerializableRun save, ref object __result)
    {
        _ = AutoAnthonyInterop.RawIsRunActive;
        ChaosBridgeConfig.PrepareRunSettings();
        Bootstrap.TryApply();
        if (!ChaosBridgeConfig.IsCharacterBridgeEnabledForActivation)
        {
            return;
        }
        Registry.EnsureScanned();
        Merge(save.Players.Select(p => p.CharacterId?.Entry), ref __result);
    }

    private static void FromHistory(MegaCrit.Sts2.Core.Runs.RunHistory history, ref object __result)
    {
        _ = AutoAnthonyInterop.RawIsRunActive;
        ChaosBridgeConfig.PrepareRunSettings();
        Bootstrap.TryApply();
        if (!ChaosBridgeConfig.IsCharacterBridgeEnabledForActivation)
        {
            return;
        }
        Registry.EnsureScanned();
        Merge(history.Players.Select(p => p.Character?.Entry), ref __result);
    }

    private static void Merge(IEnumerable<string?> entries, ref object __result)
    {
        bool any = entries.Any(e => e != null && Registry.EntryToCharacter.ContainsKey(e));
        if (!any)
        {
            return;
        }
        object? ironclad = AutoAnthonyInterop.IroncladGenChar;
        Type? genCharType = AutoAnthonyInterop.GeneratedCharacterType;
        if (ironclad == null || genCharType == null || __result is not Array existing)
        {
            return;
        }

        SortedDictionary<long, object> byValue = new();
        foreach (object? item in existing)
        {
            if (item != null)
            {
                byValue[Convert.ToInt64(item)] = item;
            }
        }
        byValue[Convert.ToInt64(ironclad)] = ironclad;

        Array merged = Array.CreateInstance(genCharType, byValue.Count);
        int i = 0;
        foreach (KeyValuePair<long, object> kv in byValue)
        {
            merged.SetValue(kv.Value, i++);
        }
        __result = merged;
    }
}

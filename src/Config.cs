using BaseLib.Config;

namespace ChaosBridge;

/// <summary>
/// Per-character pool identity during chaos runs (DEVELOP.md section 3/5): Native keeps the
/// character's own library, Colorless/ChaosXxx redirect to shared AutoAnthony pools, Off
/// drops the character from the bridge.
/// </summary>
public enum PoolMode
{
    /// <summary>v0.2 default: the character keeps its own card library.</summary>
    Native,
    /// <summary>v0.1 behavior: shared generated colorless pool.</summary>
    Colorless,
    /// <summary>Redirect to AutoAnthony's ChaosIroncladCardPool.</summary>
    Ironclad,
    /// <summary>Redirect to AutoAnthony's ChaosSilentCardPool.</summary>
    Silent,
    /// <summary>Redirect to AutoAnthony's ChaosDefectCardPool.</summary>
    Defect,
    /// <summary>Redirect to AutoAnthony's ChaosNecrobinderCardPool.</summary>
    Necrobinder,
    /// <summary>Redirect to AutoAnthony's ChaosRegentCardPool.</summary>
    Regent,
    /// <summary>Exclude the character from the bridge entirely.</summary>
    Off,
}

/// <summary>
/// ChaosBridge.cfg settings. The three new behavior switches and the existing pool-order
/// switch default to the v0.2.2 behavior. Run-sensitive settings are captured before a
/// run is created and latched when AutoAnthony reports the run active. A setting changed
/// during an active run is therefore held for the next run instead of changing pool or
/// save identity in the middle of the current run.
/// </summary>
internal class ChaosBridgeConfig : SimpleModConfig
{
    /// <summary>Master switch. False disables every ChaosBridge behavior group.</summary>
    public static bool EnableChaosBridge { get; set; } = true;

    /// <summary>Character and AutoAnthony activation/pool compatibility group.</summary>
    public static bool EnableCharacterBridge { get; set; } = true;

    /// <summary>Transform batch dedup group. It is only released inside an active AutoAnthony chaos run.</summary>
    public static bool EnableTransformBatchDedup { get; set; } = true;

    /// <summary>
    /// Legacy character content switch. Characters without an explicit override use
    /// DefaultPoolMode only while this switch and the character group are enabled.
    /// Explicit overrides still win over this legacy switch.
    /// </summary>
    public static bool EnableForAllModdedCharacters { get; set; } = true;

    /// <summary>Pool identity for every modded character without an override entry.</summary>
    public static PoolMode DefaultPoolMode { get; set; } = PoolMode.Native;

    /// <summary>Per-character overrides, format ENTRY=MODE;ENTRY2=MODE2.</summary>
    public static string PerCharacterOverrides { get; set; } = "";

    /// <summary>
    /// Stable cross-machine ModelDb pool ordering. This is a global cache behavior:
    /// enabling mounts the two getter postfixes, disabling actively removes exactly
    /// those postfixes and restores the pre-mod ModelDb cache instances this mod
    /// overwrote (see PoolOrder.Disable). If a cache field was replaced by another
    /// writer, the live value is left untouched and the incomplete restore is logged
    /// rather than reported as a vanilla restore.
    /// </summary>
    public static bool DeterministicPoolOrder { get; set; } = true;

    internal readonly record struct RunSettings(
        bool EnableChaosBridge,
        bool EnableCharacterBridge,
        bool EnableTransformBatchDedup,
        bool EnableForAllModdedCharacters,
        bool DeterministicPoolOrder,
        PoolMode DefaultPoolMode,
        string PerCharacterOverrides);

    private static readonly object RunSettingsGate = new();
    private static RunSettings? _pendingRunSettings;
    private static RunSettings? _activeRunSettings;
    private static bool _lastObservedRunActive;
    // True when the live config changed while no run was active, so the next
    // pre-run PrepareRunSettings must re-capture instead of reusing a snapshot
    // taken before the edit.
    private static bool _pendingRunSettingsDirty;
    private static long _rawObservationCount;

    // Parse noise guard: one log line per distinct bad token, not per scan call.
    private static readonly HashSet<string> BadOverrideTokensLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Number of raw run-state observations recorded through ObserveRunState.
    /// Observability surface for the verification harness; decision logic never
    /// reads it.
    /// </summary>
    internal static long RawObservationCount => Interlocked.Read(ref _rawObservationCount);

    /// <summary>Capture the settings that will be used by the next run decision.</summary>
    internal static void PrepareRunSettings()
    {
        lock (RunSettingsGate)
        {
            if (!_lastObservedRunActive)
            {
                // Re-capture only when the live config actually changed (or no
                // snapshot exists yet). Repeated From calls during character select
                // therefore keep one stable pre-run identity, while an out-of-run
                // edit - including the no-AutoAnthony case - is picked up.
                RunSettings current = CaptureCurrent();
                if (_pendingRunSettingsDirty || _pendingRunSettings == null || _pendingRunSettings.Value != current)
                {
                    _pendingRunSettings = current;
                    _pendingRunSettingsDirty = false;
                }
            }
        }
    }

    /// <summary>
    /// Observe the raw AutoAnthony run state. The false-to-true edge latches the
    /// pending (pre-run) snapshot. The true-to-false edge releases the latch and
    /// clears the pending snapshot; the next run re-captures from the then-current
    /// config at its own first observation (see PrepareRunSettings and the From
    /// entry points in Bootstrap), so an out-of-run change made through any reload
    /// path - including the OnConfigReloaded-only restore-defaults path - is not
    /// masked by a snapshot taken at run end.
    /// </summary>
    internal static void ObserveRunState(bool active)
    {
        Interlocked.Increment(ref _rawObservationCount);
        bool runEnded = false;
        lock (RunSettingsGate)
        {
            if (active && !_lastObservedRunActive)
            {
                _activeRunSettings = _pendingRunSettings ?? CaptureCurrent();
                _pendingRunSettings = null;
                _pendingRunSettingsDirty = false;
            }
            else if (!active && _lastObservedRunActive)
            {
                _activeRunSettings = null;
                _pendingRunSettings = null;
                _pendingRunSettingsDirty = false;
                runEnded = true;
            }
            _lastObservedRunActive = active;
        }
        _lastRawRunStateActive = active;
        // Notify outside the lock: the handler may reconcile global behavior
        // groups (PoolOrder) whose config reads take the same gate.
        if (runEnded)
        {
            RunEnded?.Invoke();
        }
    }

    /// <summary>
    /// Refresh the pending snapshot after a settings-UI change. The caller MUST have
    /// performed a raw run-state observation first (Bootstrap.OnConfigChanged uses
    /// AutoAnthonyInterop.RawIsRunActive) and passes its result here. While the run is
    /// active the pending snapshot is left untouched, so a mid-run edit can only
    /// affect the next run; the next run's first observation re-captures the
    /// then-current config.
    /// </summary>
    internal static void NotifySettingsChanged(bool rawRunActive)
    {
        lock (RunSettingsGate)
        {
            if (rawRunActive)
            {
                return;
            }
            _pendingRunSettings = CaptureCurrent();
            _pendingRunSettingsDirty = true;
        }
    }

    /// <summary>
    /// Handle a config reload that does not raise ConfigChanged (for example BaseLib's
    /// restore-defaults path, which calls OnConfigReloaded only). The raw run state is
    /// observed FIRST so a reload during an active run is always held for the next
    /// run - even if this is the first observation since the run started. Out of run
    /// the pending snapshot is refreshed immediately from the live config, so the
    /// deterministic-pool-order reconciliation in Bootstrap never reads a stale
    /// pending value (P1 S6).
    /// </summary>
    internal static void NotifySettingsChangedIfIdle()
    {
        // RawIsRunActive -> ObserveRunState: latches the pre-run snapshot on the
        // false->true edge, and is a no-op on the true->false edge beyond releasing
        // the latch.
        bool rawActive = AutoAnthonyInterop.RawIsRunActive;
        NotifySettingsChanged(rawActive);
    }

    // Last raw run state observed through ObserveRunState. Used only by
    // NotifySettingsChangedIfIdle, which cannot perform an observation itself.
    private static volatile bool _lastRawRunStateActive;
    private static bool RawRunStateActive => _lastRawRunStateActive;

    internal static bool IsCharacterBridgeEnabledForActivation =>
        GetDecisionSettings().EnableChaosBridge && GetDecisionSettings().EnableCharacterBridge;

    internal static bool IsCharacterBridgeEnabledForCurrentRun
    {
        get
        {
            RunSettings settings = GetDecisionSettings();
            return settings.EnableChaosBridge && settings.EnableCharacterBridge;
        }
    }

    internal static bool IsTransformBatchDedupEnabledForCurrentRun
    {
        get
        {
            RunSettings settings = GetDecisionSettings();
            return settings.EnableChaosBridge && settings.EnableTransformBatchDedup;
        }
    }

    internal static bool IsDeterministicPoolOrderEnabled => EnableChaosBridge && DeterministicPoolOrder;

    /// <summary>
    /// Run-latched view of the deterministic-pool-order gate. During an active run
    /// this is the value captured before the run; a mid-run config edit therefore
    /// cannot change the live ModelDb pool sequence. The live property above is only
    /// used by the out-of-run reconciliation path.
    /// </summary>
    internal static bool IsDeterministicPoolOrderEnabledForCurrentRun
    {
        get
        {
            RunSettings settings = GetDecisionSettings();
            return settings.EnableChaosBridge && settings.DeterministicPoolOrder;
        }
    }

    /// <summary>
    /// The run-identity snapshot currently in force (active run snapshot, else the
    /// pending pre-run snapshot, else the live config). Registry uses it as the key
    /// for its per-run registration rebuild.
    /// </summary>
    internal static RunSettings DecisionSettings => GetDecisionSettings();

    /// <summary>
    /// Raised after the raw AutoAnthony run state transitions true -> false.
    /// Bootstrap uses it to reconcile deferred global behavior groups (PoolOrder)
    /// at a safe run boundary.
    /// </summary>
    internal static event Action? RunEnded;

    /// <summary>
    /// Resolves the pool mode for a character entry. Explicit override hits win only
    /// after the total and character group gates have passed. Otherwise the legacy
    /// EnableForAllModdedCharacters switch gates between DefaultPoolMode and Off.
    /// </summary>
    internal static PoolMode MappingFor(string entry) => MappingFor(entry, GetDecisionSettings());

    /// <summary>
    /// Resolve the pool mode against an explicit run-identity snapshot. Registry
    /// passes the snapshot it is rebuilding for so a concurrent config edit cannot
    /// change the decision half-way through a scan.
    /// </summary>
    internal static PoolMode MappingFor(string entry, RunSettings settings)
    {
        if (!settings.EnableChaosBridge || !settings.EnableCharacterBridge)
        {
            return PoolMode.Off;
        }

        PoolMode? overridden = LookupOverride(settings.PerCharacterOverrides, entry);
        if (overridden.HasValue)
        {
            return overridden.Value;
        }
        return settings.EnableForAllModdedCharacters ? settings.DefaultPoolMode : PoolMode.Off;
    }

    private static RunSettings GetDecisionSettings()
    {
        lock (RunSettingsGate)
        {
            return _activeRunSettings ?? _pendingRunSettings ?? CaptureCurrent();
        }
    }

    private static RunSettings CaptureCurrent()
    {
        return new RunSettings(
            EnableChaosBridge,
            EnableCharacterBridge,
            EnableTransformBatchDedup,
            EnableForAllModdedCharacters,
            DeterministicPoolOrder,
            DefaultPoolMode,
            PerCharacterOverrides ?? string.Empty);
    }

    private static PoolMode? LookupOverride(string raw, string entry)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }
            foreach (string item in raw.Split(';'))
            {
                string trimmed = item.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                int eq = trimmed.IndexOf('=');
                if (eq <= 0)
                {
                    WarnOnce(trimmed, "missing the ENTRY=MODE separator");
                    continue;
                }
                string key = trimmed[..eq].Trim();
                string modeToken = trimmed[(eq + 1)..].Trim();
                if (key.Length == 0 || modeToken.Length == 0)
                {
                    WarnOnce(trimmed, "empty entry or mode");
                    continue;
                }

                // Validate EVERY token, including keys that do not match the
                // character currently being resolved. Enum.TryParse accepts numeric
                // text (for example 999) and returns an undefined underlying value
                // without throwing; Enum.IsDefined plus the leading-letter check
                // rejects numeric values and requires a named PoolMode.
                if (!Enum.TryParse(modeToken, ignoreCase: true, out PoolMode parsed)
                    || !Enum.IsDefined(typeof(PoolMode), parsed)
                    || !char.IsLetter(modeToken[0]))
                {
                    WarnOnce(trimmed, "not a defined PoolMode name (numeric or undefined enum values are rejected)");
                    continue;
                }

                if (!string.Equals(key, entry, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                return parsed;
            }
        }
        catch (Exception e)
        {
            // A malformed config value must never escape the config parser and must
            // never silently change a pool decision: log and fall back to "no hit".
            Bootstrap.Log.Error($"ChaosBridge: config PerCharacterOverrides parsing failed; ignoring overrides for this decision: {e.Message}");
        }
        return null;
    }

    private static void WarnOnce(string token, string reason)
    {
        if (BadOverrideTokensLogged.Add(token))
        {
            Bootstrap.Log.Error($"ChaosBridge: config PerCharacterOverrides: ignoring invalid item '{token}' ({reason}; expected ENTRY=<PoolMode name>).");
        }
    }
}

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
        PoolMode DefaultPoolMode,
        string PerCharacterOverrides);

    private static readonly object RunSettingsGate = new();
    private static RunSettings? _pendingRunSettings;
    private static RunSettings? _activeRunSettings;
    private static bool _lastObservedRunActive;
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
                _pendingRunSettings = CaptureCurrent();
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
        lock (RunSettingsGate)
        {
            if (active && !_lastObservedRunActive)
            {
                _activeRunSettings = _pendingRunSettings ?? CaptureCurrent();
                _pendingRunSettings = null;
            }
            else if (!active && _lastObservedRunActive)
            {
                _activeRunSettings = null;
                _pendingRunSettings = null;
            }
            _lastObservedRunActive = active;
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
        }
    }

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
    /// Resolves the pool mode for a character entry. Explicit override hits win only
    /// after the total and character group gates have passed. Otherwise the legacy
    /// EnableForAllModdedCharacters switch gates between DefaultPoolMode and Off.
    /// </summary>
    internal static PoolMode MappingFor(string entry)
    {
        RunSettings settings = GetDecisionSettings();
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
            DefaultPoolMode,
            PerCharacterOverrides ?? string.Empty);
    }

    private static PoolMode? LookupOverride(string raw, string entry)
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
                WarnOnce(trimmed);
                continue;
            }
            string key = trimmed[..eq].Trim();
            string modeToken = trimmed[(eq + 1)..].Trim();
            if (key.Length == 0 || modeToken.Length == 0)
            {
                WarnOnce(trimmed);
                continue;
            }
            if (!string.Equals(key, entry, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (Enum.TryParse(modeToken, ignoreCase: true, out PoolMode mode))
            {
                return mode;
            }
            WarnOnce(trimmed);
        }
        return null;
    }

    private static void WarnOnce(string token)
    {
        if (BadOverrideTokensLogged.Add(token))
        {
            Bootstrap.Log.Error($"ChaosBridge: config PerCharacterOverrides: ignoring invalid item '{token}' (expected ENTRY=MODE with a PoolMode name).");
        }
    }
}

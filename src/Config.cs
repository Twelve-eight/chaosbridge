using BaseLib.Config;

namespace ChaosBridge;

/// <summary>
/// Per-character pool identity during chaos runs (DEVELOP.md §3/§5): Native keeps the
/// character's own library, Colorless/ChaosXxx redirect to shared AA pools, Off drops
/// the character from the bridge.
/// </summary>
public enum PoolMode
{
    /// <summary>v0.2 default: the character keeps its own card library — zero getter patches, independent pool identity.</summary>
    Native,
    /// <summary>v0.1 behavior: shared generated colorless pool (AA's ColorlessPoolContentsPatch swaps its contents).</summary>
    Colorless,
    /// <summary>Redirect to AA's ChaosIroncladCardPool (advanced usage).</summary>
    Ironclad,
    /// <summary>Redirect to AA's ChaosSilentCardPool (advanced usage).</summary>
    Silent,
    /// <summary>Redirect to AA's ChaosDefectCardPool (advanced usage).</summary>
    Defect,
    /// <summary>Redirect to AA's ChaosNecrobinderCardPool (advanced usage).</summary>
    Necrobinder,
    /// <summary>Redirect to AA's ChaosRegentCardPool (advanced usage).</summary>
    Regent,
    /// <summary>Exclude the character from the bridge entirely (no registration, no activation carrier).</summary>
    Off,
}

/// <summary>
/// ChaosBridge.cfg — Settings → Mod Settings (BaseLib SimpleModConfig auto-UI from
/// these static properties; file written to mod_configs/ChaosBridge.cfg).
/// v0.2: per-character pool identity (PoolMode) via a default plus per-entry overrides
/// ("ENTRY=MODE;ENTRY2=MODE2"). EnableForAllModdedCharacters keeps its v0.1 property
/// name so old config files still parse; v0.1's MappingKind was never persisted (the
/// old cfg only stored the bool), so the enum cutover leaves no dead aliases.
/// </summary>
internal class ChaosBridgeConfig : SimpleModConfig
{
    /// <summary>Master switch: characters without an override entry use DefaultPoolMode
    /// when this is on, and are excluded (Off) when it is off. Explicit
    /// PerCharacterOverrides entries still win over this switch (deliberate intent).</summary>
    public static bool EnableForAllModdedCharacters { get; set; } = true;

    /// <summary>Pool identity for every modded character without an override entry.</summary>
    public static PoolMode DefaultPoolMode { get; set; } = PoolMode.Native;

    /// <summary>Per-character overrides, format "ENTRY=MODE;ENTRY2=MODE2" (entry and mode
    /// token case-insensitive; invalid items are skipped and logged once).</summary>
    public static string PerCharacterOverrides { get; set; } = "";

    /// <summary>Rule B: stable cross-machine ModelDb pool ordering. Disable only to
    /// reproduce vanilla mod-load-order behavior.</summary>
    public static bool DeterministicPoolOrder { get; set; } = true;

    // parse noise guard: one log line per distinct bad token, not per scan call
    private static readonly HashSet<string> BadOverrideTokensLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Resolves the pool mode for a character entry (DEVELOP.md §5): an explicit
    /// override hit wins; otherwise the master switch gates between DefaultPoolMode
    /// and Off.
    /// </summary>
    internal static PoolMode MappingFor(string entry)
    {
        PoolMode? overridden = LookupOverride(entry);
        if (overridden.HasValue)
        {
            return overridden.Value;
        }
        return EnableForAllModdedCharacters ? DefaultPoolMode : PoolMode.Off;
    }

    private static PoolMode? LookupOverride(string entry)
    {
        string raw = PerCharacterOverrides;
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

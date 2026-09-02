using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using BaseLib.Config;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Modding;
#if CHAOSBRIDGE_AUTOANTHONY
using AutoAnthony;
using ChaosCardGenerator;
#endif

namespace ChaosBridge;

/// <summary>
/// ChaosBridge — universal Auto-Anthonyology character compat.
///
/// AutoAnthony's activation chain (ChaosCharacterMapping.From) type-checks the five
/// ENGINE characters only; every modded character is invisible to it and the random
/// pools silently never activate for them. ChaosBridge maps ANY modded character:
///   - activation carrier  = Ironclad (From -> Ironclad keeps AA's activation /
///     snapshot / MP contract running; Colorless is stripped by NormalizeCharacters
///     and would deactivate the run),
///   - pool identity       = generated colorless pool (AA's ColorlessPoolContentsPatch
///     already swaps ColorlessCardPool contents; GetCards(Colorless) builds on demand
///     with ActiveSeed -> deterministic in MP),
///   - starting deck       = kept native (BasicCountFor(Colorless) = 0, no forgeable
///     basic slots).
/// Zero-config by default; per-character overrides via ChaosBridge.cfg.
///
/// Coexistence: a getter already patched by another bridge (e.g. Spire1's built-in
/// interop) is skipped via Harmony.GetPatchInfo — first bridge wins, logged.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class Bootstrap
{
    public const string ModId = "ChaosBridge";

    internal static Logger Log { get; } = new(ModId, MegaCrit.Sts2.Core.Logging.LogType.Generic);

    private static Harmony? _harmony;
    private static bool _hooked;

    // ---- registration tables (int-folded values: the cctor must not reference
    // AutoAnthony types — the Spire1 bridge's empirically-confirmed blocker) ----
    internal static readonly ConcurrentDictionary<Type, string> RegisteredCharacters = new();
    internal static readonly ConcurrentDictionary<string, Type> EntryToCharacter = new();

    public static void Initialize()
    {
        ModConfigRegistry.Register(ModId, new ChaosBridgeConfig());

        _harmony = new Harmony(ModId);

        TryApply();
        if (!HookApplied)
        {
            // Mod load order between unrelated mods follows the user's mod list;
            // AutoAnthony may load after us. Watch every subsequent assembly load.
            if (!_hooked)
            {
                _hooked = true;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                Log.Info("ChaosBridge deferred — waiting for AutoAnthony to load.");
            }
        }
    }

    internal static bool HookApplied { get; private set; }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        try
        {
            // Only retries TryApply (the From postfixes). Character scanning is lazy at
            // first From call — by then every assembly, including late-loaded ones, is
            // in the AppDomain and their characters appear in ModelDb.AllCharacters.
            TryApply();
        }
        catch (Exception e)
        {
            Log.Error($"ChaosBridge assembly-load hook failed: {e.Message}");
        }
    }

    private static void TryApply()
    {
        if (HookApplied || _harmony == null)
        {
            return;
        }
        bool present = AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => a.GetName().Name == "AutoAnthony");
        if (!present)
        {
            return; // stay silent until it shows up
        }
#if CHAOSBRIDGE_AUTOANTHONY
        int patched = FromPostfixes.Apply(_harmony);
        HookApplied = true;
        // No character scan here: ModelDb.AllCharacters constructs CharacterModel
        // instances that require the loaded content tables — at mod-initializer time
        // they are empty (proven by smoke: KeyNotFoundException 'CHARACTER.IRONCLAD').
        // Scanning is lazy, on the first From call (run activation, DB guaranteed
        // loaded, still before ActivateAsync enumerates pools).
        Log.Info($"ChaosBridge active ({patched} From postfixes; characters registered lazily at first run).");
#else
        Log.Info("ChaosBridge built as stub (no AutoAnthony compile reference) — inactive.");
#endif
    }

    // ---- character scanning ----

    private static readonly HashSet<Type> EngineCharacters =
    [
        typeof(MegaCrit.Sts2.Core.Models.Characters.Ironclad),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Silent),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Defect),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Necrobinder),
        typeof(MegaCrit.Sts2.Core.Models.Characters.Regent),
    ];

    private static bool _scanned;

    /// <summary>Lazily scan once, at the first From call (run activation): ModelDb
    /// content tables are guaranteed populated by then.</summary>
    internal static void EnsureScanned()
    {
        if (_scanned)
        {
            return;
        }
        _scanned = true;
        ScanAndRegister(reportChanges: true);
    }

    /// <summary>
    /// Register every modded character (AllCharacters minus engine five) that is
    /// opted in (config default auto) and not already claimed by another bridge
    /// (its CardPool getter already Harmony-patched).
    /// </summary>
    internal static void ScanAndRegister(bool reportChanges)
    {
        try
        {
            foreach (CharacterModel character in ModelDb.AllCharacters)
            {
                Type type = character.GetType();
                if (EngineCharacters.Contains(type) || RegisteredCharacters.ContainsKey(type))
                {
                    continue;
                }

                string entry = ModelDb.GetId(type).Entry;
                if (ChaosBridgeConfig.MappingFor(entry) == MappingKind.Off)
                {
                    continue;
                }

                MethodInfo? getter = AccessTools.PropertyGetter(type, nameof(CharacterModel.CardPool));
                if (getter == null)
                {
                    Log.Error($"ChaosBridge: {type.Name} has no CardPool getter — skipped.");
                    continue;
                }
                if (Harmony.GetPatchInfo(getter) != null)
                {
                    Log.Info($"ChaosBridge: {type.Name} CardPool already patched by another bridge — deferring.");
                    continue;
                }

#if CHAOSBRIDGE_AUTOANTHONY
                _harmony?.Patch(getter, prefix: new HarmonyMethod(typeof(PoolPrefix), nameof(PoolPrefix.Replace)));
#endif
                RegisteredCharacters[type] = entry;
                EntryToCharacter[entry] = type;
                if (reportChanges)
                {
                    Log.Info($"ChaosBridge: registered {type.Name} ({entry}) -> carrier Ironclad, pool Colorless, native starting deck.");
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"ChaosBridge scan failed: {e.Message}");
        }
    }
}

#if CHAOSBRIDGE_AUTOANTHONY
/// <summary>Postfixes for AutoAnthony's internal ChaosCharacterMapping.From overloads
/// (resolved reflectively — the class is internal).</summary>
internal static class FromPostfixes
{
    internal static int Apply(Harmony harmony)
    {
        Type? mappingType = Type.GetType("AutoAnthony.Patches.ChaosCharacterMapping, AutoAnthony");
        if (mappingType == null)
        {
            Bootstrap.Log.Error("ChaosBridge: ChaosCharacterMapping type not found — From not patched.");
            return 0;
        }
        int count = 0;
        foreach (MethodInfo from in mappingType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     .Where(m => m.Name == "From"))
        {
            ParameterInfo[] ps = from.GetParameters();
            string? postfixName = ps.Length == 1 ? ps[0].ParameterType.Name switch
            {
                nameof(CharacterModel) => nameof(FromCharacter),
                nameof(MegaCrit.Sts2.Core.Saves.SerializableRun) => nameof(FromSave),
                nameof(MegaCrit.Sts2.Core.Runs.RunHistory) => nameof(FromHistory),
                _ => null,
            } : null;
            if (postfixName == null)
            {
                continue;
            }
            try
            {
                harmony.Patch(from, postfix: new HarmonyMethod(typeof(FromPostfixes), postfixName));
                count++;
            }
            catch (Exception e)
            {
                Bootstrap.Log.Error($"ChaosBridge: patch From({ps[0].ParameterType.Name}) failed: {e.Message}");
            }
        }
        return count;
    }

    private static void FromCharacter(CharacterModel character, ref GeneratedCharacter? __result)
    {
        if (__result != null || character == null)
        {
            return;
        }
        Bootstrap.EnsureScanned();
        if (Bootstrap.RegisteredCharacters.ContainsKey(character.GetType()))
        {
            // Activation carrier is always Ironclad: Colorless would be stripped by
            // NormalizeCharacters and deactivate the run (see class doc).
            __result = GeneratedCharacter.Ironclad;
            Bootstrap.Log.Info($"ChaosBridge: {character.GetType().Name} -> Ironclad activation carrier (colorless pool).");
        }
    }

    private static void FromSave(MegaCrit.Sts2.Core.Saves.SerializableRun save, ref GeneratedCharacter[] __result)
    {
        Bootstrap.EnsureScanned(); // save loading can precede any new activation
        Merge(save.Players.Select(p => p.CharacterId?.Entry), ref __result);
    }

    private static void FromHistory(MegaCrit.Sts2.Core.Runs.RunHistory history, ref GeneratedCharacter[] __result)
    {
        Bootstrap.EnsureScanned(); // history rendering can precede any new activation
        Merge(history.Players.Select(p => p.Character?.Entry), ref __result);
    }

    private static void Merge(IEnumerable<string?> entries, ref GeneratedCharacter[] result)
    {
        bool any = entries.Any(e => e != null && Bootstrap.EntryToCharacter.ContainsKey(e));
        if (!any)
        {
            return;
        }
        result = result.Append(GeneratedCharacter.Ironclad).Distinct().OrderBy(c => c).ToArray();
    }
}

/// <summary>Prefix for modded characters' CardPool getter: colorless pool during chaos runs.</summary>
internal static class PoolPrefix
{
    internal static bool Replace(ref CardPoolModel __result)
    {
        if (!ChaosRunDefinitions.IsRunActive)
        {
            return true; // non-chaos run: original pool
        }
        // AA's ColorlessPoolContentsPatch swaps ColorlessCardPool contents to generated
        // cards; pointing identity there carries rewards/shops/prism enumeration along.
        __result = ModelDb.CardPool<ColorlessCardPool>();
        return false;
    }
}
#endif

// ---- config ----

public enum MappingKind { Auto, Off, Colorless, Ironclad, Silent, Defect, Necrobinder, Regent }

/// <summary>
/// ChaosBridge.cfg — Settings → Mod Settings (BaseLib SimpleModConfig auto-UI from
/// these static properties; file written to mod_configs/ChaosBridge.cfg).
/// v0.1: single master toggle. Per-character overrides (MappingKind per entry) are
/// the designed extension point — see docs/chaosbridge-design.md §2.6; the enum
/// already carries the pool names so future config keys never break old files.
/// </summary>
internal class ChaosBridgeConfig : SimpleModConfig
{
    /// <summary>Master switch: map every unrecognized modded character to the
    /// generated colorless pool (Ironclad activation carrier, native starting deck).</summary>
    public static bool EnableForAllModdedCharacters { get; set; } = true;

    internal static MappingKind MappingFor(string entry)
    {
        return EnableForAllModdedCharacters ? MappingKind.Auto : MappingKind.Off;
    }
}

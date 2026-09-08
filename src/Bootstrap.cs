using System.Reflection;
using BaseLib.Config;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
#if CHAOSBRIDGE_AUTOANTHONY
using AutoAnthony;
using ChaosCardGenerator;
#endif

namespace ChaosBridge;

/// <summary>
/// ChaosBridge — universal Auto-Anthonyology character compat, v0.2 per-character
/// independent pools.
///
/// v0.1 mapped every modded character onto the one shared generated colorless pool.
/// v0.2 (user order 2026-09-04) abandons that: in chaos runs each character keeps its
/// OWN registered card pool (PoolMode.Native — content = all cards usable by that
/// character; independent identity by construction), while AA's machinery keeps
/// running through the same three-layer split:
///   - activation carrier  = Ironclad (From -> Ironclad keeps AA's activation /
///     snapshot / MP contract running; Colorless is stripped by NormalizeCharacters
///     and would deactivate the run),
///   - pool identity       = per config: NATIVE (default — own library, zero getter
///     patches; rewards/transforms flow from the character's real card set) /
///     COLORLESS or a ChaosXxx pool (v0.1-style redirect) / OFF,
///   - starting deck       = native (AA never patches a modded character's StartingDeck).
/// AA cannot generate pools for new characters (GeneratedCharacter, its card type
/// tables and its component catalogs are hard-keyed inside its assembly), so a
/// character's own pool is the only independent identity a bridge can provide; the
/// generated colorless pool stays reachable to everyone through AA's own
/// ColorlessPoolContentsPatch (shop colorless section, colorless generators, transforms).
///
/// Same-card-multiple-characters (DEVELOP.md §4): rule A — the bridge never creates
/// duplicate-id pools; rule B — PoolOrder pins ModelDb's pool scan order across
/// machines (engine-only, active without AutoAnthony); rule C — Registry logs a
/// shared-card audit naming the deterministic ID-scan owner.
///
/// Coexistence: a getter already patched by another bridge (e.g. Spire1's built-in
/// interop) is skipped via Harmony.GetPatchInfo — first bridge wins, logged.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class Bootstrap
{
    public const string ModId = "ChaosBridge";

    internal static Logger Log { get; } = new(ModId, LogType.Generic);

    private static Harmony? _harmony;
    private static bool _hooked;

    /// <summary>Registry patches non-Native pool getters through this; null before
    /// Initialize completes.</summary>
    internal static Harmony? Bridge => _harmony;

    public static void Initialize()
    {
        ModConfigRegistry.Register(ModId, new ChaosBridgeConfig());

        _harmony = new Harmony(ModId);

        // Rule B is an engine-only determinism fix: it must apply (and log) even in
        // stub builds where AutoAnthony is absent, hence outside the ifdef below.
        PoolOrder.Apply(_harmony);
        TransformBatchDedup.Apply(_harmony);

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
            // first From call — by then every assembly is in the AppDomain and their
            // characters appear in ModelDb.AllCharacters.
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
        Log.Info($"ChaosBridge active ({patched} From postfixes; characters registered lazily at first run; pool identity per ChaosBridge.cfg).");
#else
        Log.Info("ChaosBridge built as stub (no AutoAnthony compile reference) — bridge inactive; deterministic pool order only.");
#endif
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
        Registry.EnsureScanned();
        if (Registry.RegisteredCharacters.ContainsKey(character.GetType()))
        {
            // Activation carrier is always Ironclad: Colorless would be stripped by
            // NormalizeCharacters and deactivate the run (see class doc).
            __result = GeneratedCharacter.Ironclad;
            Bootstrap.Log.Info($"ChaosBridge: {character.GetType().Name} -> Ironclad activation carrier (pool identity per config).");
        }
    }

    private static void FromSave(MegaCrit.Sts2.Core.Saves.SerializableRun save, ref GeneratedCharacter[] __result)
    {
        Registry.EnsureScanned(); // save loading can precede any new activation
        Merge(save.Players.Select(p => p.CharacterId?.Entry), ref __result);
    }

    private static void FromHistory(MegaCrit.Sts2.Core.Runs.RunHistory history, ref GeneratedCharacter[] __result)
    {
        Registry.EnsureScanned(); // history rendering can precede any new activation
        Merge(history.Players.Select(p => p.Character?.Entry), ref __result);
    }

    private static void Merge(IEnumerable<string?> entries, ref GeneratedCharacter[] result)
    {
        bool any = entries.Any(e => e != null && Registry.EntryToCharacter.ContainsKey(e));
        if (!any)
        {
            return;
        }
        result = result.Append(GeneratedCharacter.Ironclad).Distinct().OrderBy(c => c).ToArray();
    }
}
#endif

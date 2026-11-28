# ChaosBridge

Universal Auto-Anthonyology character compatibility for Slay the Spire 2.

## What it does (v0.2)

[Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)
(AA) generates random card pools per run, but only recognizes the five engine
characters. Any modded character (workshop Watcher, Spire1 characters, any
BaseLib character mod) is invisible to AA: the random pool silently never
activates for them.

ChaosBridge v0.2 **abandons v0.1's shared-colorless-pool mapping**. Each modded
character now keeps its **own card pool** during chaos runs:

- **Activation carrier = Ironclad.** AA's `ChaosCharacterMapping.From` gets
  `GeneratedCharacter.Ironclad` for modded characters, keeping AA's activation /
  snapshot / MP contract running. (A `Colorless` return value would be stripped
  by AA's `NormalizeCharacters` and deactivate the run — the carrier must be a
  real pool character.)
- **Pool identity = the character's own library (NATIVE, default).** The
  character's `CardPool` getter is left untouched: rewards, shops, combat card
  generation and transforms flow from the cards the character mod actually
  ships. Independent identity by construction — two modded characters never
  share a pool. AA's generated colorless pool stays reachable to everyone
  through AA's own patches (shop colorless section, colorless generators,
  transforms), so the chaos flavor remains.
- **Starting deck = native.** AA never patches a modded character's
  `StartingDeck`, so the native starting deck is kept automatically.

AA cannot generate pools for new characters (`GeneratedCharacter`, its card
type tables and its component catalogs are hard-keyed inside its assembly), so
a character's own pool is the only independent identity a bridge can provide.

## Same card, multiple characters

A card id that lives in two pools (shared card between two character mods,
mod-added colorless cards) resolves via the engine's first-wins ID scan —
which used to depend on mod load order, so two machines could resolve the same
card to DIFFERENT pools. ChaosBridge pins the order:

- deterministic `ModelDb.AllCardPools` ordering: engine character pools →
  modded character pools (sorted by id, ordinal) → shared pools. Active with
  or without AA (`DeterministicPoolOrder`, default on);
- registration-time shared-card audit: every duplicate id is logged with the
  deterministic owner (`shared-card audit` lines).

ChaosBridge never creates duplicate-id pools itself.

## Coexistence

A character whose `CardPool` getter is already patched by another bridge
(e.g. Spire1's built-in interop for its own characters) is skipped —
first bridge wins, logged as `deferring`. ChaosBridge then only claims
characters nobody else owns.

If several characters share one `CardPool` getter (a mod may implement the
abstract getter once in a base class), only one redirect identity can physically
live on that getter: the claimant is chosen by `ModelId.Entry` (ordinal — the
same cross-machine-stable handle the pool order uses), a sibling configured for
the same mode redirects through that one prefix, and a sibling configured for a
DIFFERENT redirect stays on its own library with an `error` log line. The
prefix gates on the character instance, not just the getter, so a shared getter
never hands one character another character's pool.

## Configuration

Settings → Mod Settings → ChaosBridge:

- `DefaultPoolMode` (default `Native`): `Native` keeps each character's own
  library; `Colorless` restores the v0.1 shared generated colorless pool;
  `Ironclad`…`Regent` redirect to one of AA's character pools (advanced);
  `Off` excludes every non-overridden modded character.
- `PerCharacterOverrides`: `"ENTRY=MODE;ENTRY2=MODE2"` — per-character
  override of the pool mode (entry as printed at registration, e.g.
  `SPIRE1-WATCHER=Colorless`).
- `EnableForAllModdedCharacters` (default on): master switch from v0.1;
  off = characters without an explicit override are excluded.
- `EnableChaosBridge` (default on): master switch. Off disables every
  ChaosBridge behavior group (character bridge, transform dedup, pool order).
- `EnableCharacterBridge` (default on): the character/AA carrier and pool
  identity group.
- `EnableTransformBatchDedup` (default on): the transform-batch
  without-replacement group. It only acts inside an active AA chaos run.
- `DeterministicPoolOrder` (default on): the pool-order fix above.

### When settings take effect (run-latched)

`EnableChaosBridge`, `EnableCharacterBridge`, `EnableTransformBatchDedup`,
`EnableForAllModdedCharacters`, `DefaultPoolMode` and `PerCharacterOverrides`
are captured into a pre-run snapshot (at mod init / the first `From` call /
an out-of-run settings change) and latched when AA reports the run active.
Changing them mid-run can only affect the NEXT run; the current run keeps
its captured identity/save data. `DeterministicPoolOrder` follows the same
rule for the active run: a mid-run toggle is held until the run ends, then
reconciled (apply re-mounts the ordering postfixes; off removes exactly the
owned postfixes and restores the pre-mod ModelDb cache instances it wrote,
leaving foreign cache values untouched).

BaseLib's "restore defaults" path fires `OnConfigReloaded` only; ChaosBridge
handles that path too, so a restored default is picked up without a restart.
An in-run restore is still held for the next run.

What "off" means per group:
- master/character off: the bridge callbacks are fail-closed (vanilla
  pass-through); ChaosBridge does not claim it physically unpatch every
  retained callback from Harmony.
- transform off: the gate lets vanilla transform sampling run; the mounted
  callbacks stay inert.
- pool order off: the two owned `ModelDb` postfixes are physically removed and
  the pre-mod cache instances are restored when the mod's own value is still
  live (foreign replacements are reported, never overwritten).

Config is local — see the multiplayer note.

## Requirements

- **Current Version**: `0.2.5` (rebuilt & verified against Slay the Spire 2 **`v0.114.0`**, `min_game_version: 0.111.0`)
- **Steam Workshop**: [3801304105](https://steamcommunity.com/sharedfiles/filedetails/?id=3801304105)
- **Manual Install**: download the latest zip from [GitHub Releases](https://github.com/Twelve-eight/chaosbridge/releases) and extract into `<Slay the Spire 2>/mods/` (avoid enabling both Workshop and local copies simultaneously).
- Auto-Anthonyology (without it, the bridge part is inactive; the pool-order fix still applies)
- BaseLib ≥ 3.4.5
- Slay the Spire 2 ≥ 0.111.0 (rebuilt & verified on `v0.114.0`)

## Build

```bash
dotnet build ChaosBridge.csproj -c Release \
  -p:Sts2Path="<path-to-Slay-the-Spire-2>" \
  -p:CopyToModsFolderOnBuild=false
```

The optional AutoAnthony compile-time reference lives in `.tmp/interop-refs/AutoAnthony.dll` (copied from a local workshop install); without it the mod builds as a stub (pool-order fix only).

## Multiplayer note

ChaosBridge config is local. If players in a lobby disagree on which characters
are bridged or on pool modes, the activation set diverges between clients.
Keep settings aligned across the lobby (same rule as AA's own settings). The
deterministic pool order removes the load-order class of divergence for
duplicate card ids.

Three settings change card content, so they belong to the same agreement:
`DefaultPoolMode` / `PerCharacterOverrides` (which pool a character draws
from), `EnableTransformBatchDedup` (which card a transform draws) and
`DeterministicPoolOrder` (which pool owns a duplicate card id). Given identical
settings and identical mods, each of them is a pure function of cross-machine
stable keys — engine array order and `ModelId.Entry` — and the dedup sampler
draws the same number of RNG values as vanilla. Diverging settings are not
reconciled automatically.

## Verified

Each line states exactly what has been observed; nothing else is claimed.

- Engine contract (checked against the decompiled 0.111.0 sources, 2026-10-26):
  `ModelDb.AllCardPools` is `AllCharacterCardPools.Concat(AllSharedCardPools).Distinct()`
  and both pool getters short-circuit from the private `_allCardPools` /
  `_allCharacterCardPools` fields, so writing the sorted sequence back into those
  fields is the only fix that survives the second read; `CardModel.Pool` resolves
  duplicate ids first-wins over that sequence; the engine orders are Ironclad,
  Silent, Regent, Necrobinder, Defect and Colorless, Curse, Deprecated, Event,
  Quest, Status, Token; `CharacterModel.CardPool` is abstract, so every character
  has a real override to patch.
- Build: the 0.2.2 Release build was clean (0 warnings, 2026-09-30). The 0.2.3
  payload was built from b3fc265 on 2026-10-20; its warning count was not
  recorded, and no build was run for the 2026-10-26 review.
- Live smoke, seed CB2901 (2026-09-04, v0.2.0 payload; install with Spire1 +
  workshop Watcher + Mesugaki): registration audit as designed — 4 characters
  deferred to Spire1's bridge, `SPIRE1-WATCHER` claimed `pool NATIVE (own
  library)`, `deterministic pool order applied (5 custom pools sorted)`,
  shared-card audit clean; an engine-character chaos run (Silent) was unaffected.
  That run predates the 0.2.2 reflection cutover and the 0.2.3 behaviour groups.
- Behaviour checks that are argued statically, not observed live (2026-10-26):
  - transform sampling consumes exactly one `Rng` draw per card (`Rng.NextItem`
    fast-paths an array and calls `NextInt` once), the same as vanilla, and the
    exclusion filter is applied to the vanilla option list without re-filtering —
    so dedup cannot shift the RNG stream, only the picked index;
  - the pool order is a total order on cross-machine-stable keys (engine array
    position for engine pools, `ModelId.Entry` ordinal otherwise; mod load order
    is a PriorityQueue heap order and is never used as a tie-break).
- NOT verified yet (needs a live session):
  - NATIVE end-to-end with a ChaosBridge-owned selectable character under the
    0.2.3 payload (the current install has no selectable unclaimed modded
    character; it needs Spire1 temporarily stashed, or a third-party character
    mod installed) — checklist in DEVLOG.md.
  - v0.1 behaviour regression (Colorless mode) under 0.2.3.
  - Multiplayer: two clients, same seed, bridged character — identical pools,
    transform results and save identity.
  - An install without Auto-Anthonyology (the soft-dependency path since 0.2.2).

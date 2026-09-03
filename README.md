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
- `DeterministicPoolOrder` (default on): the pool-order fix above.

Config is local — see the multiplayer note.

## Requirements

- Auto-Anthonyology (without it, the bridge part is inactive; the pool-order
  fix still applies)
- BaseLib ≥ 3.4.5
- Slay the Spire 2 ≥ 0.111.0

## Build

```
cd chaosbridge
dotnet build -c Release
```

Deploys to the game's `mods/ChaosBridge/` folder. The AutoAnthony compile-time
reference lives in `.tmp/interop-refs/AutoAnthony.dll` (copied from the
workshop install); without it the mod builds as a stub (pool-order fix only).

## Multiplayer note

ChaosBridge config is local. If players in a lobby disagree on which characters
are bridged or on pool modes, the activation set diverges between clients.
Keep settings aligned across the lobby (same rule as AA's own settings). The
deterministic pool order removes the load-order class of divergence for
duplicate card ids.

## Verified

- Build: strong-reference and stub forms both compile clean (0 warnings).
- Seed CB2901 (2026-09-04, live install with Spire1 + workshop Watcher +
  Mesugaki): registration audit exactly right — 4 characters deferred to
  Spire1's bridge, `SPIRE1-WATCHER` claimed `pool NATIVE (own library)`,
  `deterministic pool order applied (5 custom pools sorted)`, shared-card
  audit clean; engine-character chaos run (Silent) unaffected.
- NATIVE end-to-end with a ChaosBridge-owned selectable character: pending
  (current install has no selectable unclaimed modded character; requires
  temporarily stashing Spire1 or installing a third-party character mod).
- v0.1 behavior regression (Colorless mode): pending.

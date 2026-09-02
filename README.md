# ChaosBridge

Universal Auto-Anthonyology character compatibility for Slay the Spire 2.

## What it does

[Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)
(AA) generates random card pools per run, but only recognizes the five engine
characters. Any modded character (workshop Watcher, Spire1 characters, any
BaseLib character mod) is invisible to AA: the random pool silently never
activates for them.

ChaosBridge maps **every** modded character automatically:

- **Activation carrier = Ironclad.** AA's `ChaosCharacterMapping.From` gets
  `GeneratedCharacter.Ironclad` for modded characters, keeping AA's activation /
  snapshot / MP contract running. (A `Colorless` return value would be stripped
  by AA's `NormalizeCharacters` and deactivate the run — the carrier must be a
  real pool character.)
- **Pool identity = generated colorless pool.** The modded character's
  `CardPool` getter returns `ColorlessCardPool` during chaos runs; AA's
  `ColorlessPoolContentsPatch` already swaps its contents for generated cards.
  `GetCards(Colorless)` builds on demand with `ActiveSeed` — deterministic in
  multiplayer.
- **Starting deck = native.** Kept as the character mod intended
  (`BasicCountFor(Colorless) = 0`; no forged basic slots).

Zero configuration: install and every modded character works with AA.

## Coexistence

A character whose `CardPool` getter is already patched by another bridge
(e.g. Spire1's built-in interop for its own characters) is skipped —
first bridge wins, logged as `deferring`. ChaosBridge then only claims
characters nobody else owns.

## Configuration

Settings → Mod Settings → ChaosBridge:

- `EnableForAllModdedCharacters` (default on): master switch. Off = every
  modded character keeps its normal pool.

Per-character pool overrides (map a specific character to a specific chaos
pool) are the designed extension point; see
`sts2-spire1/docs/chaosbridge-design.md` §2.6.

## Requirements

- Auto-Anthonyology (without it, this mod is silently inactive)
- BaseLib ≥ 3.4.5
- Slay the Spire 2 ≥ 0.111.0

## Build

```
cd chaosbridge
dotnet build -c Release
```

Deploys to the game's `mods/ChaosBridge/` folder. The AutoAnthony compile-time
reference lives in `.tmp/interop-refs/AutoAnthony.dll` (copied from the
workshop install); without it the mod builds as an inert stub.

## Multiplayer note

ChaosBridge config is local. If players in a lobby disagree on which characters
are bridged, the activation set diverges between clients. Keep settings aligned
across the lobby (same rule as AA's own settings).

## Verified

- CB2702–CB2706 + live session (2026-09-02): workshop Watcher fully owned by
  ChaosBridge — registration + carrier log lines, chaos colorless cards dealt,
  native Watcher starters, runs to completion.
- Coexistence (CB2601/CB2602): Spire1 characters deferred to Spire1's own
  bridge; no double-patching.

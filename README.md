# ChaosBridge（混沌桥 — 东尼算法模组角色兼容）

Universal [Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028) character compatibility for Slay the Spire 2.

> **简体中文简介**：[Auto-Anthonyology（东尼算法）](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028) 的通用模组角色兼容层。让任意 BaseLib 模组角色在混沌局中保持各自独立卡池，并提供跨机器确定性卡池排序与同批次变形去重（如潘多拉魔盒不再抽出重复卡牌）。未安装 Auto-Anthonyology 时桥接功能自动休眠，无副作用。

- **Current Version**: `0.2.5` (built & verified against Slay the Spire 2 **`v0.114.0`**; `min_game_version: 0.111.0` is retained from earlier releases and **has not been runtime-verified on pre-`0.114.0` hosts (`[U]`)** — players on older game builds should upgrade to `v0.114.0` if load issues occur)
- **Steam Workshop**: [3801304105](https://steamcommunity.com/sharedfiles/filedetails/?id=3801304105)
- **Dependencies**: [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) `>= 3.4.5` ([GitHub Releases](https://github.com/Alchyr/BaseLib-StS2/releases)); optional [Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)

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
(e.g. [Spire1](https://github.com/Twelve-eight/sts2-spire1)'s built-in interop for its own characters) is skipped —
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
  `SPIRE1-IRONCLAD=Colorless`).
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

## 安装 / Installation

- **Steam 创意工坊**：订阅 [ChaosBridge](https://steamcommunity.com/sharedfiles/filedetails/?id=3801304105)、[BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) 与（可选）[Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028)。
- **手动安装（GitHub Releases）**：从本仓库 [Releases](https://github.com/Twelve-eight/chaosbridge/releases) 下载最新压缩包，解压至 `<Slay the Spire 2>/mods/`，得到 `mods/ChaosBridge/{ChaosBridge.dll,ChaosBridge.json}`（**请勿**同时启用工坊版与手动本地版，以免双加载冲突）。

## Requirements

- [BaseLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3737335127) ≥ 3.4.5 ([GitHub Releases](https://github.com/Alchyr/BaseLib-StS2/releases))
- [Auto-Anthonyology](https://steamcommunity.com/sharedfiles/filedetails/?id=3786611028) (optional runtime soft dependency; without it, the bridge stays inactive and only deterministic pool ordering applies)
- Slay the Spire 2 `v0.114.0` (built & verified on `v0.114.0`; `manifest` `min_game_version: 0.111.0` is retained from earlier releases and unverified on pre-`0.114.0` hosts `[U]`)

## Building from source

Requires the **.NET 9 SDK** and a local Slay the Spire 2 install (`sts2.dll` / `0Harmony.dll`). Auto-Anthonyology is a runtime-only soft dependency accessed purely via reflection — **no `AutoAnthony.dll` is needed at build time**.

```bash
dotnet build ChaosBridge.csproj -c Release \
  -p:Sts2Path="<path-to-Slay-the-Spire-2>" \
  -p:CopyToModsFolderOnBuild=false
```

Output: `.godot/mono/temp/bin/Release/ChaosBridge.dll` alongside `ChaosBridge.json`.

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

> **Tip**: You can use [MpConfigSync](https://github.com/Twelve-eight/sts2-mpconfigsync) to automatically sync the host's BaseLib mod settings to all peers at run start.

## Verification Scope

- **`v0.2.5` on Slay the Spire 2 `v0.114.0`**: Release build passes cleanly against `v0.114.0` (`sts2.dll`) with zero compile-time Auto-Anthonyology assembly reference; loads cleanly to main menu alongside BaseLib `3.4.8` and companion mods.
- **Still pending live playtest coverage**: full end-to-end multiplayer runs with a ChaosBridge-claimed third-party modded character and `Colorless` override regression tests (see `DEVLOG.md` for detailed engineering logs).

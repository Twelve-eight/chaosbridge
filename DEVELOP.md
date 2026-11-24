# DEVELOP.md — ChaosBridge v0.2「每角色独立卡牌池」

> 用户需求（2026-09-04）：「抛弃 chaosbridge 的现有实现方案，开发 mod，使其能自动将
> [可被某角色调用的所有卡牌]这个集合映射到一个独立的卡牌池，以兼容 AutoAnthony。
> 解决同卡被多角色可用的问题。」
> v0.1 设计（共享无色池方案）存档于 `sts2-spire1/docs/chaosbridge-design.md`；本文为
> v0.2 现行契约，实现、审查、验证均以本文为准。

---

## 1. 需求语义裁决

### 1.1 「独立的卡牌池」是什么

AA（Auto-Anthonyology）的按局随机内容以 `GeneratedCharacter` 枚举为键（5 引擎角色 +
Colorless，`ChaosCardGenerator/GeneratedCharacter.cs`）。为 modded 角色新增一个
「AA 生成型随机池」**不可行**，三处硬编码全部长在 AA 自己的程序集里：

| 硬编码 | 位置 | 不可扩展的原因 |
|---|---|---|
| `GeneratedCharacter` 枚举 | `ChaosCardGenerator/GeneratedCharacter.cs` | 模 6 个值；AA 的卡类、目录、快照全按它编解码 |
| 生成池卡类表 | `AutoAnthony/ChaosCardRegistry.cs:13-27`（反射扫 AA 自身程序集 `ChaosCard000..` 等基类） | 定义→卡类的槽位映射 `TypesFor()` 只认 AA 程序集内的类型 |
| 每角色组件目录 | `ChaosCardGenerator/CharacterComponentCatalogs.cs` | 生成器的"原子"（机制素材）按引擎角色编写 |

因此 v0.2 的「独立池」**不是随机生成池，而是角色自己的真实卡库**：
**每个 modded 角色 C 在混沌局中的卡池 = C 自己的原生卡池（内容 = 可被 C 调用的所有卡牌，
即 C 的卡库）**。独立性天然成立：引擎里每个角色本就各有一个池（BaseLib
`CustomCardPoolModel` / 角色模组自带 `XxxCardPool`），无共享、无重复身份。

### 1.2 「兼容 AutoAnthony」的落点

混沌局中 C 保留自身卡库身份，同时 AA 的机器全部正常运转：

- **激活**：`ChaosCharacterMapping.From(C)` → 载体 `Ironclad`（v0.1 结论不变——
  `NormalizeCharacters` 剥离 Colorless（`ChaosRunDefinitions.cs:1262`），载体只管让
  `SeedBeforeSingleplayerPatch`（`:32-38`，From=null 即 `DeactivateRun()` 全局熄火）、
  MP 快照/恢复链跑通）。
- **无色池照常混沌**：AA 的 `ColorlessPoolContentsPatch` 只看 `IsRunActive`
  （`:17`）就换掉 `ColorlessCardPool` 内容 → 商店无色区（`MerchantInventory.cs:116`）、
  无色生成卡（JackOfAllTrades 等）、变形回退池（`CardFactory.cs:172`）对**所有角色**
  （含 C）照常产出 chaos 无色卡。混沌风味保留。
- **C 的奖励/生成/变形走自家卡库**：`CardCreationOptions.ForRoom` 用
  `player.Character.CardPool`（`CardCreationOptions.cs:101`）；我们不重定向该 getter
  （Native 模式）→ 奖励出 C 自己的卡。变形 `original.Pool`（`CardModel.cs:306`）对
  C 的原生卡解析到 C 的原生池 → 产出 C 自己的卡 = **正确行为**（v0.1 的 Pandora 类
  「紫卡泄漏」在 Native 模式下按定义不可能发生：池内容没有被换过，变形结果与池同源）。

### 1.3 被否决的替代方案（备忘）

| 方案 | 否决原因 |
|---|---|
| v0.1 全员→无色池 | 多 modded 角色共享一个池身份：同局奖励同质化；角色卡库完全不可见；Pandora 类泄漏需要逐 mod 特修 |
| 为 C 生成独立 AA 随机池 | §1.1：枚举/类型表/组件目录三重硬编码，需重写 AA 生成器，且无 AA 授权的扩展点 |
| 新建运行时池实例装 C 的可用集 | 新池类型需进 `_contentById`（`SerializableReward.CardPoolIds` 反序列化要 `GetById` 双端命中）+ 冻结时机 + `ModelDb` 静态缓存失效，纯增风险；而原生池已经是合法注册、身份唯一的池 |

---

## 2. 机制契约（本节锚点 = 实现的事实依据）

### 2.1 AA 侧

- `ChaosRunDefinitions.IsRunActive` / `IsCharacterRunActive(gc)`（`ChaosRunDefinitions.cs:160,166`）— 唯一混沌态闸门。
- `From(SerializableRun)` / `From(RunHistory)`：按玩家角色 ID 映射，postfix 补条目（v0.1 已实现）。
- `ActivateAsync`（`:270`）：按 `SupportedPools`（=5 引擎，`:103-111`）生成定义；
  载体 Ironclad 的池会生成但无人消费（纯 modded 局约数秒一次性开销，v0.1 同款，接受）。
- `BasicCountFor`（`:1427`）：Silent=12/Colorless=0/其余=10 —— 只影响引擎角色的
  起手替换；C 的 `StartingDeck` getter 不被 AA patch → 原生起手天然保留。
- `ColorlessPoolContentsPatch`（`:15-42`）：`AllCards` prefix；对 `ColorlessCardPool`
  实例返回 52 张 chaos 无色卡（`ActivePreserveOriginalCards` 时拼
  `OriginalCardsForPreservedPool(Colorless)`；`CaptureOriginalColorlessCards` 在首次
  激活时快照原生 65 张并断言数量，`:1551-1561`）。
- `CapturedRewardPoolPatch` → `NormalizeCapturedPools`（`CharacterPoolPatchRouting.cs:33-52`）：
  只把 5 个**引擎原生池**重绑到 Chaos 池；认不得 C 的原生池——但 C 的奖励在激活后
  才生成（getter 未重定向→池本来就是原生池，无 stale 问题）✓。
- `CountFor`（`:1412`）：Silent=94/Colorless=52/其余=92。
- MP：`PrimeRunPayload(ActiveCharacters, ActiveSeed, GetAllCards())`
  （`SeedBeforeSingleplayerPatch.cs:63`）只携带 AA 生成池；常规奖励/卡牌按引擎存档走
  `SerializableReward.CardPoolIds`（模型 ID 引用，双端必须能 `GetById` → C 的池在双端
  都注册，前提是双端装了 C 的角色 mod，这本就是角色 mod 的既有要求）。

### 2.2 引擎侧

- `CardPoolModel.AllCards` virtual + 懒缓存（`CardPoolModel.cs:44-53`）；`AllCardIds`
  非 virtual，由 `AllCards` 派生（`:60`）。**Native 模式两个都不 patch。**
- `CardModel.Pool`（`CardModel.cs:298-318`）：`ModelDb.AllCardPools.FirstOrDefault(p =>
  p.AllCardIds.Contains(Id))`，未命中抛 `InvalidProgramException`。顺序 = 引擎六池
  （`AllCharacters` 硬编码序，固定 0.113 源 `ModelDb.cs:146-154`）→ BaseLib 自定义角色池（AllCharacters
  postfix 附加，`ContentPatches.cs:151-159`）→ 7 个共享池（`ModelDb.cs:126-135`）。
  **自定义池之间的先后 = mod 加载顺序 = 跨机器不稳定** → 同卡双池时解析结果不稳定，
  这是「同卡被多角色可用」问题的根源（§4.3 规则 B 修它）。
- 跨池重复卡 ID 合法、无校验（引擎 NOT FOUND 重复检查）；后果是 first-wins 决定
  变形候选集与卡框美术（`VisualCardPool`，`CardModel.cs:325`）。
- `AllCardPools` 与 `AllCharacterCardPools` 各有私有静态缓存字段
  （`_allCardPools` / `_allCharacterCardPools`，`ModelDb.cs:28-32`），`Preload()`
  在启动期即物化 → 排序补丁必须**写回缓存字段**才对后续读取生效（§4.3）。

### 2.3 Spire1 桥参考（Watcher 原生池接管的先例）

`sts2-spire1/mod/Spire1Code/Interop/AutoAnthonyCompatBridge.cs:212-253`：
`AllCards` prefix（chaos 内容替换）+ `AllCardIds` postfix（并集保 ID 可解析）。
**v0.2 Native 模式不需要这一对**（内容不换、ID 本来就在）——它是「借用池内容」方案
的补丁；「自有池」方案天然免除。Colorless 模式沿用 v0.1 的 getter 重定向即可。

---

## 3. 三层映射模型 v2

| 层 | v0.1 | v0.2 默认（Native） | 说明 |
|---|---|---|---|
| 激活载体 | Ironclad | **Ironclad（不变）** | AA 契约要求，对用户隐藏 |
| 池身份 | 共享 `ColorlessCardPool` | **C 的原生池（getter 不 patch）** | 独立、唯一、已注册 |
| 起手 | 原生 | **原生（不变）** | getter 不被 AA patch，天然成立 |

模式表（每角色可选，`MappingKind`）：

| 模式 | 池身份 getter 行为（仅混沌局） | 用途 |
|---|---|---|
| `Native`（默认） | 不 patch，原生池 | 保留角色卡库身份（本版核心） |
| `Colorless` | → `ModelDb.CardPool<ColorlessCardPool>()` | v0.1 兼容行为 |
| `Off` | 不注册该角色（From 不补 → 该角色不触发激活载体） | 退出兼容 |

（`Ironclad/Silent/...` 等 `ChaosXxx` 池选项保留枚举位以兼容旧配置文件，实现按
Colorless 同款 getter 重定向处理；文档标注为进阶用法。）

---

## 4. 「同卡被多角色可用」问题 — 规则 A/B/C 与 getter 归属（规则 E）

### 规则 A：canonical ownership（桥永不制造重复）

桥**不新建池实例**、不复制卡进别的池。共享卡（无色、token、多角色 mod 的公共卡）的
`Pool` 归属保持引擎原生池。Native 模式零新建 → 规则 A 由构造保证。

### 规则 B：确定性池序（跨机器一致解析）

自定义池之间的 ID 扫描先后今天取决于 mod 加载顺序（跨机器、跨 mod 列表排序不稳定，
MP 双端可能解析到不同池 → 变形候选集分歧）。补丁：

- postfix `ModelDb.get_AllCardPools` 与 `get_AllCharacterCardPools`；
- **稳定排序**：块 0 = 引擎六角色池（原相对序；固定 0.113 源 `ModelDb.cs:146-154`，Fool 最后），块 1 = 其余角色池（自定义，按
  `ModelId.Entry` ordinal 升序），块 2 = 7 个共享池（原相对序），块 3 = 组合序列里
  不属于任何角色、也不是引擎池的池（同样按 `ModelId.Entry` ordinal，再按类型全名
  破平）；加载顺序永远不作 tie-break（同优先级 mod 的出队顺序是 `PriorityQueue` 堆序，
  见 `docs/knowledge/sts2/systems/mod-loading.md` §1.5/§6.4）；
- 排序结果经反射**写回私有缓存字段** `_allCardPools` / `_allCharacterCardPools`
  （`Preload` 已物化缓存，getter 短路读缓存，见 §2.2）；
- 合并序列 `_allCardPools` 写回或重写成功后清空**已解析卡的** `CardModel._pool` 记忆（`CardModel.Pool`
  first-wins 懒缓存；`Preload` 在 `ExecuteDeferred` 会先解析全部卡，正常启动时该步为空操作；
  局外开关启用/挂载重试/引擎缓存失效后重建才实际生效）。只对 `_allCardPools` 做；
  `Disable` **不清空**——已解析卡保持原池身份（已验收消费者契约）；清空失败只记一次日志，
  不回退已验证的缓存写回；只覆盖 `_contentById` 的 canonical 卡（`MutableClone` 是
  `MemberwiseClone`，既有 clone 不被回扫；声明生效路径均在局外，无活 clone）；
- **不 gate 在混沌局**：这是普适的确定性修复（非混沌局同样受益）；引擎行为不变
  （原版无自定义池 → 序列原样）。配置开关 `DeterministicPoolOrder=true`。
- 无 AA 依赖 → 不在 `CHAOSBRIDGE_AUTOANTHONY` ifdef 内，stub 构建也生效。

### 规则 C：注册期共享 ID 审计

`EnsureScanned` 时对全部自定义角色池两两求 `AllCardIds` 交集，并把每个自定义池与
引擎的 6 个角色池 + 全部 7 个共享池（Colorless/Curse/Deprecated/Event/Quest/
Status/Token，与 `PoolOrder.EngineSharedPoolOrder` 同一清单；固定 0.113 源
`ModelDb.cs:146-154`）逐对比较；命中即打日志：
`ChaosBridge: shared card <ID> in <PoolA> & <PoolB> — ID-scan owner: <winner>
(deterministic order)`。只记录，不改行为（规则 B 已保证 winner 跨机器一致）。
池为空的角 skipped。
- audit 的原生池读取发生在事务的“已卸载自有前缀、且无他桥前缀”窗口（P1 S7）：
  `TryCaptureNativePool` 先复查无自有前缀，再读 `character.CardPool` 并物化
  `AllCards`；任何一步失败即 fail-closed、不写审计记录、整个扫描不提交。
- audit 行里的 `shared card <ID>` 先按 `ModelId.Entry` ordinal 排序再取首项（原实现取
  `HashSet` 枚举首项，字符串哈希按进程随机化 → 双端同内容打出不同 ID）。

### 规则 E：共享 getter 的确定性归属（2026-10-26）

`CharacterModel.CardPool` 是 abstract，但 mod 可以只在基类实现一次 → 多个角色解析到
**同一个** `MethodInfo`，而物理状态（Harmony prefix + `RedirectPoolTypes` 侧表）是按
getter 存的。旧实现在这种共享 getter 上按“注册顺序最后一个赢”写
`RegisteredGetterModes`：Native 角色会覆盖兄弟角色的 redirect 提交（配置的 redirect
静默失效），反过来的顺序则把 Native 角色重定向到别人的池；而注册顺序 = `AllCharacters`
顺序 = mod 加载顺序 = 跨机器不稳定。

现契约：
- **前缀门是逐角色的**：`ReplaceColorless`/`ReplaceChaosPool` 取 `__instance`，用
  `RegisteredModes[角色真实类型]` 判定；共享 getter 上的 prefix 对非声明角色直通原生池。
- **物理唯一声明者**：`BuildGetterClaims` 预扫描按 `ModelId.Entry` ordinal 最小的角色
  作为该 getter 的 claimant，只有 claimant 做 getter 事务（探测/卸载/挂载/原生捕获）。
- **兄弟角色**只提交身份，不碰 getter、也不写 audit（读到的可能是 claimant 的重定向池，
  违反 S7）。
- 两个角色要求**不同 redirect** 而同 getter：无法同时表达 → 兄弟降级为 NATIVE（自身卡库）
  并打 `error` 日志；同 mode 的兄弟共享同一个 prefix。
- `RegisteredGetterModes` 退化为“该 getter 当前有人声明”的桥接标记（值只作日志诊断），
  由 `modeDecisions` 中 redirect 项重建，Native/Off 不再能覆盖声明。

---

## 5. 配置面（BaseLib SimpleModConfig，`mod_configs/ChaosBridge.cfg`）

```csharp
public enum PoolMode { Native, Colorless, Ironclad, Silent, Defect, Necrobinder, Regent, Off }
public static PoolMode DefaultPoolMode = PoolMode.Native;      // 下拉框
public static string PerCharacterOverrides = "";               // LineEdit："ENTRY=MODE;..."（大小写不敏感，解析容错，坏项跳过并告警）
public static bool DeterministicPoolOrder = true;
public static bool EnableForAllModdedCharacters = true;        // 总开关（保留 v0.1 字段名，旧配置不炸）
```

- `MappingFor(entry)`：override 命中 → 该值；否则 `EnableForAllModdedCharacters` ?
  `DefaultPoolMode` : `Off`。
- `Off` 角色：不进注册表（From 不补、无载体）；已进局的存档回落原版行为。
- v0.1 的 `MappingKind` 枚举被 `PoolMode` 取代；配置文件迁移：读到旧值 `Auto` →
  `Native`，其余按名映射，未知值告警回落默认（CFG 是文本 ini，读旧文件不抛异常）。

---

### 5.1 行为组开关（r2）

```csharp
public static bool EnableChaosBridge = true;            // 总开关：关闭 = 所有行为组 fail-closed
public static bool EnableCharacterBridge = true;        // 角色桥接/载体/池身份组
public static bool EnableTransformBatchDedup = true;    // 变形批去重组（仅混沌局内生效）
public static bool DeterministicPoolOrder = true;       // 池序组（无 AA 依赖）
```

- 总开关关闭时不安装新的行为补丁；已经挂载的角色桥接/变形回调保留在
  Harmony 表中，但回调闸门使其原版直通（fail-closed），因此**不声称已物理
  卸载全部 Harmony 条目**。池序组是例外：关闭会精确卸载本模组的两个
  postfix 并恢复本模组写过的 ModelDb 私有缓存实例（外部写入者替换过的
  值绝不覆盖，只记录）。
- 角色桥接关闭时：From 不补载体、池 getter 前缀直通原生池；变形组关闭时
  变形回调直通原版采样。

### 5.2 run-latched / reload / restore-defaults 语义（r2，P1 S6）

- `EnableChaosBridge`、`EnableCharacterBridge`、`EnableTransformBatchDedup`、
  `EnableForAllModdedCharacters`、`DefaultPoolMode`、`PerCharacterOverrides`
  以及 `DeterministicPoolOrder` 都进入 `RunSettings` 快照：局外准备（mod 初始化、
  首次 From、局外设置变更/重载）时捕获，AA 报告 run active 时锁存；局内修改只
  影响下一局，当前局的池身份/存档语义不变。
- `DeterministicPoolOrder` 的锁存视图只在局内生效；局外立即以 live 配置协调：
  - 启用 → 重挂两个 postfix（若未挂或上次失败则重试）；
  - 关闭 → 精确卸载自有 postfix 并恢复本模组写过的缓存实例；
  - 局内切换延迟到 run-end 边沿（`RunEnded`）再协调；即使 run 被放弃没有配置
    编辑，也会在 raw run-state true→false 边沿协调。
- BaseLib `restore-defaults` 只触发 `OnConfigReloaded`（不触发 `ConfigChanged`）：
  `NotifySettingsChangedIfIdle` 先观测 raw run-state，局外同步刷新 pending 快照，
  随后同一处理器里的池序协调读取的是**新**快照（修复旧 pending 快照遮蔽）；
  局内 restore-defaults 仍只影响下一局。

## 6. 工程结构

```
chaosbridge/src/
├─ Bootstrap.cs        # ModInitializer；AA 探测 + AssemblyLoad 兜底 + lazy scan 编排；
│                      # FromPostfixes（载体映射 x3）；registration 表（int 折叠原则不变）
├─ Registry.cs         # 扫描与注册决策（模式解析 → 是否 patch getter；规则 C 审计）
├─ PoolAssignment.cs   # getter prefix（仅 Colorless/ChaosXxx 模式）；Native 模式零 patch
├─ PoolOrder.cs        # 规则 B：AllCardPools/AllCharacterCardPools 确定性排序 + 缓存写回（无 AA 依赖）
 TransformBatchDedup.cs  # 规则 D:CardCmd.Transform / CardFactory.CreateRandomCardForTransform
                        # 批量转换无放回采样(修 PandorasBox 单次开出重复 CHAOS_CARD 的缺陷)
└─ Config.cs           # PoolMode + SimpleModConfig + 解析/迁移
```

不变式（从 v0.1/Spire1 桥继承，违反即缺陷）：
1. cctor/字段初始化器不得引用 `AutoAnthony` 类型（beforefieldinit 永久缓存
   TypeInitializationException 事故）；注册表值用 int 折叠或纯托管类型。
2. 角色扫描只在首次 `From` 调用（DB 已加载、`ActivateAsync` 枚举池之前）。
3. patch 前查 `Harmony.GetPatchInfo`，他桥已占 → 让位 + 日志（Spire1 三角色继续走
   Spire1 自家桥）。
4. 非 `#if CHAOSBRIDGE_AUTOANTHONY` 代码路径必须无 AA 类型引用（stub 构建 = 纯
   规则 B 生效 + 日志说明未启用桥）。
5. 所有 Harmony 挂载点集中两个文件（Bootstrap/PoolOrder），反射解析点逐处 try/catch
   + 日志，单点失败不炸全局。

## 7. 共存 / MP / 风险

- **Spire1 共存**：Native 模式下两者互不接触（我们不 patch getter；Spire1 patch 它自家的
  三角色 + 观者）。Colorless 模式恢复 v0.1 让位规则。观者在 ChaosBridge 单装时走 Native
  （其 83 张紫卡全程可见可用——比 v0.1+Pandora 补丁更简洁且语义更忠实）。
- **MP**：双端需同版本 ChaosBridge + 同配置（配置是本地的——卷七 C 档分歧源教训；
  文档明示进 lobby 前对齐；规则 B 使池序不再依赖加载顺序，消除一整类双端分歧）。
- 风险表：

| 风险 | 缓解 |
|---|---|
| AA 更新改 From/池 API | 强类型引用（构建期炸）；反射点集中 |
| 排序补丁与未来 BaseLib/AA 对 AllCardPools 的其它 postfix 冲突 | postfix 只重排+写回缓存，不改元素集；`GetPatchInfo` 幂等（重复 patch 自家方法无害，跳过重复挂载） |
| 角色池 getter 懒物化（首次读 AllCards 在我们的审计之前） | 审计读 `AllCardIds` 前先读一次 `AllCards` 强制物化；Preload 通常已完成 |
| 配置本地分歧 | 文档 + lobby 对齐提醒（Act4Heart P-12 同族） |
| 旧 cfg 含 `MappingKind.Auto` | §5 迁移规则 |

## 8. 验证计划

1. **结构**：构建（有/无 AutoAnthony interop 双形态）；ilverify 级检查不强制，
   以构建警告清零 + 日志锚点为准。
2. **冒烟锚点**（`--autoslay --seed` 扫，日志 = `%APPDATA%/SlayTheSpire2/logs/godot.log`）：
   - 注册行：`ChaosBridge: registered <Char> (<entry>) -> pool NATIVE (own library)`
   - 排序行：`ChaosBridge: deterministic pool order applied (N custom pools sorted)`
   - 审计行：`ChaosBridge: shared-card audit: ...`（有/无共享卡两态）
   - 载体行：`ChaosBridge: <Char> -> Ironclad activation carrier`
   - 局内： chaos 无色卡照常出现（商店/无色生成）；C 自家卡在奖励中出现；
     原生起手保留；全程无 `InvalidProgramException`；胜利通关。
3. **同卡多角色**：构造双 modded 角色局（如 AFTP 双角色），日志显示确定性 winner；
   双端同种子局对比（MP 手测，暂缓——自动扫不含 MP）。
4. **回归**：Colorless 模式跑一把确认 v0.1 行为可复现（配置回退路径）。

## 9. 版本

- `ChaosBridge.json` → `0.2.0`；README 同步重写「How it works」。

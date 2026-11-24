# DEVLOG — chaosbridge

Reverse-chronological build log. Recovery anchor: this file + DEVELOP.md should be
enough to resume with zero chat context. v0.1 history (sessions 26-28) lives in
`sts2-spire1/DEVLOG.md`; design archive: `sts2-spire1/docs/chaosbridge-design.md`.

> **2026-09-04 项目已交接给 omp**。接手入口：`HANDOFF-20260904.md`（状态/待办/环境/
> 锚点速查），基线 commit `598e7b3`。

## 2026-09-04 — v0.2.0「每角色独立卡牌池」(session: chaosbridge-v02-native)

### 用户指令

「抛弃 chaosbridge 的现有实现方案，开发 mod，使其能自动将[可被某角色调用的所有卡牌]
这个集合映射到一个独立的卡牌池，以兼容 autoanthony。试想解决同卡被多角色可用的问题。」
会话中途追加：zcode 套餐限并发 1 → 全程单线程，子代理不可用时收回主会话自做（实施）。

### 语义裁决（详见 DEVELOP.md §1）

- AA 生成型随机池对 modded 角色不可扩展（GeneratedCharacter 枚举 / ChaosCardRegistry
  类型表 / CharacterComponentCatalogs 三处硬编码在 AA 程序集）→「独立池」= 角色自己的
  原生卡池（内容 = 可被该角色调用的所有卡牌）。
- 载体仍 Ironclad（NormalizeCharacters 剥 Colorless，SeedBeforeSingleplayerPatch 的
  From=null 即全局 DeactivateRun）。
- Native 模式零 getter patch：奖励/商店/生成/变形全部走角色真实卡库；Pandora 类泄漏
  按定义消失（池内容没被换过）。

### 同卡多角色问题的三规则（DEVELOP.md §4）

- A: 桥永不建重复 ID 池。
- B: `ModelDb.get_AllCardPools`/`get_AllCharacterCardPools` postfix 稳定排序
  （引擎五池 → 自定义池按 ModelId.Entry ordinal → 七共享池），**写回私有缓存字段**
  `_allCardPools`/`_allCharacterCardPools`（Preload 已物化，不写回只对首次读生效）。
  引擎-only 时序列原样（原版等价）。无 AA 依赖，stub 构建也生效。
- C: 注册期共享 ID 审计（两两 + 对引擎池），日志给出确定性归属者
  （PoolOrder.Compare 为唯一全序，排序与审计共用）。

### 实现（src/，全部本会话写入）

- `Config.cs`：PoolMode 枚举（Native 默认）+ SimpleModConfig 四属性 +
  `PerCharacterOverrides` 解析（"ENTRY=MODE;..."，坏项一次性告警）。v0.1 MappingKind
  干净切换（旧 cfg 只存过 bool，无死别名）。override 优先于总开关（DEVELOP §5 语义）。
- `PoolOrder.cs`：规则 B。身份快路径（getter 短路后同一实例 O(1)）；
  Traverse 写回缓存，字段缺失一次性告警。
- `Registry.cs`（#if 内）：懒扫描/让位/注册 + 规则 C 审计（原生池读取先于任何 patch）。
- `PoolAssignment.cs`（#if 内）：非 Native 模式 getter prefix（= v0.1 PoolPrefix 推广）。
- `Bootstrap.cs`：v0.2 编排；FromPostfixes 不变（引用改走 Registry）；PoolPrefix/旧配置删除。
- 不变式全程保持：cctor 无 AA 引用；patch/反射逐点 try/catch；GetPatchInfo 让位。

### 验证（诚实清单）

- 构建：强引用 + stub 双形态均 0 警告 0 错误（强引用版已部署
  `G:\steam\steamapps\common\Slay the Spire 2\mods\ChaosBridge\`）。
- 冒烟 CB2901（--autoslay，实机 Spire1+工坊Watcher+Mesugaki 安装）：
  - `ChaosBridge active (3 From postfixes...)` ✓
  - BaseLib 自动补齐新配置字段并回存 ✓（旧 cfg 无损迁移实证）
  - `deterministic pool order applied (5 custom pools sorted)` ✓
  - 让位 4 个（Spire1 三 port + 工坊 Watcher，getter 被 Spire1 桥占用）✓
  - `registered Watcher (SPIRE1-WATCHER) -> pool NATIVE (own library)` ✓
    （注意：同名两类——工坊 WATCHER 被 Spire1 桥接管而让位；Spire1 内部 SPIRE1-WATCHER
    未被其桥接管，由本桥注册）
  - `shared-card audit: clean (1 modded pools, no shared ids)` ✓
  - 本局为引擎 Silent（CHAOS_SILENT_* 正常出牌、奖励正常）——共存无回归 ✓
- **PENDING（不可本机闭环，需授权）**：① NATIVE 模式端到端（需要一个未被 Spire1 桥
  接管且可选的 modded 角色；现安装所有可选 modded 角色都归 Spire1 桥——需临时挪走
  Spire1（v0.1 e2e 同款操作，需用户授权）或装第三方角色 mod）；② Colorless 模式
  回归跑一把；③ MP 双端确定性（人工）。
  （2026-10-26 静态复核：②③ 的确定性已静态论证，① 的静态前提已确认；三项实机验收仍未做，
  跑法与判据见文末 2026-10-26 条目的冒烟清单。）

### 跨项目发现（转交 sts2-spire1）

1. **Spire1 桥的 Pandora 修复在实机失效**：`WatcherCardPool.AllCards/AllCardIds`
   patch 报 "You can only patch implemented methods... Patch the declared method
   CardPoolModel::get_AllCards instead" —— 工坊版 WatcherCardPool 未 override 这两个
   属性。正确修法：挂基类声明方法 + prefix 内 `__instance is WatcherCardPool` 过滤
   （AA 的 ColorlessPoolContentsPatch 同款模式）。影响：当前实机工坊 Watcher 的
   紫卡泄漏修复 = 未生效。
2. AA `CaptureOriginalColorlessCards` 硬断言 65 张无色卡，实测 73（mods 向无色池加卡），
   启动期 "Startup initialization failed without blocking game startup"（session 27
   已知 benign 报错的新证据）；且 PreserveOriginalCards 开启时激活路径会再触发
   （OriginalCardsForPreservedPool→Capture）→ AA+加卡 mod 组合的真隐患，AA 侧问题。

### 环境备注

- 构建：`NUGET_PACKAGES="G:\omp works\.npm-cache\nuget-packages" dotnet build -c Release`
  （仓库根执行）；AutoAnthony interop dll 在 `.tmp/interop-refs/`。
- 冒烟：`SlayTheSpire2.exe --autoslay --seed <S>`（Spire1 的 AutoSlay 门），
  日志 `%APPDATA%\SlayTheSpire2\logs\godot.log`。同种子同角色。
- 实机 mods：BaseLib / ChaosBridge / Mesugaki(=Regent 皮肤类，无 CharacterModel) /
  RegentFemPortraits / Spire1 / Sts2RichPresenceFix + 工坊 Watcher。

## Session 4 - 2026-09-12 (文档对齐)

### 修正
DEVELOP.md 第 6 节工程结构漏了 `src/TransformBatchDedup.cs`. 该文件是 commit
aaab5d3 (2026-09-08) 加入的规则 D:CardCmd.Transform / CardFactory
.CreateRandomCardForTransform 的批量转换改为无放回采样, 修掉 PandorasBox 单次
开出重复 CHAOS_CARD 的缺陷(种子 AZ49CAAUZK0F). 已补入结构图.

### 遗留(未做, 记录以便续接)
- README.md 的 Verified 章节仍把 NATIVE 端到端与 Colorless 回归标为待验证,
  且未提 TransformBatchDedup.
- HANDOFF-20260904.md 基于 598e7b3, 已落后 HEAD 两个提交.

---

## 2026-09-12 (夜) astra-advice 项 9 修复: 去重冷启动 (主会话单线)

- **缺陷**: 排除集合从**空**开始, 而 DedupSample 只在非空时介入并跳过原函数——
  没有任何路径把第一次采样结果写进集合。集合永远为空, 去重从未启动
  (证据包探针: 12 次调用集合恒空)。这是"永远进不去"型缺陷: 只在非空集合上
  测过滤是测不出来的, 必须从空集合走第一张+第二张。
- **修复**: 新增 `RecordResult` postfix 于 `CardFactory.CreateRandomCardForTransform`:
  批次内**每一次**产出 (vanilla 路径或去重路径) 都记录进批次排除集。第一张
  播种, 第二张起前缀去重生效; 批次外无操作; 与前缀已加条目幂等。
- **走查** (建议的最小反例): 空集第一张 → vanilla + 记录 ✓; 第二张同源 →
  被过滤重抽 ✓; 不同源 → 不误伤 ✓; 池被排空 → 回退 vanilla (重复优于坏变形,
  设计如此) ✓; 批次外调用 → 无操作 ✓。
- **验证**: 隔离构建 0 错误, 已部署实机。实机验收: 单次 PandorasBox 变形
  一批不再出现两张同卡。

---

## 附: 会话输入与工作顺序 (2026-09-12~13, 全量见 docs/session-log-2026-09-12-13.md)

与本仓库直接相关的用户输入序列:
1. (astra-advice 项 9 去重冷启动) → RecordResult postfix (2088662)。
2. GPT6-Astra 二轮 (嵌套批次内层 BatchEnd 清空外层集合) → 深度计数加固 (8e3fee3)。
开放项: PoolOrder provenance 丢失 (二轮复审标记, 待排期)。

## 2026-09-13 紧急: 启动栈溢出闪退 (真机三连崩 0xc00000fd)

- **现象**: 无工作室 logo, 黑屏 ~30s, 闪退。Windows 事件日志三次 0xc00000fd
  (栈溢出, 13:50/13:52/13:54), 日志终止于 BaseLib 后期阶段, 无托管异常。
- **根因**: CB-3 修复引入的 `ResolvedCharacterPools()` 在 Compare 被外部调用
  (BaseLib 后期阶段/审计) 时读取 `ModelDb.AllCharacterCardPools` —— 该 getter
  的 postfix 就是 Reorder, 形成**重入风暴** (每次比较重入一次完整重排序),
  主线程卡死 ~30s 后栈溢出。旧代码的同款 getter 读取被 allPoolsSequence 门控
  且嵌套层级有界, 因此此前未暴露。
- **修复**: ResolvedCharacterPools 删除; provenance 改为**持久字段**
  `_characterProvenance` (由 Reorder 成功路径写入, 永不清空, 永不在 Compare
  路径读 getter)。null 时 Compare 回退 pre-CB-3 分类 (未知池=block 1),
  即历史行为, 数学上不可递归。
- **真机验证**: 重启进主菜单 20,983ms (正常范围), 进程存活, 无崩溃。
- 教训并入: **任何 Harmony postfix 的目标 getter, 其回调链上严禁再读同一 getter**
  ——重入面必须在写 postfix 时论证, 不能靠"通常没人调用"。

## 2026-09-14 astra 第三轮审查交接记录

当前隔离构建 exit 0, 3 warnings. 使用当前构建 DLL 的 binary recheck 已证明: 第一张 transform sample 会记录进排除集, nested BatchEnd 不清除 outer state, 持久 provenance 下 foreign pool 为 block 3 且排在 Colorless 后. 夹具没有调用真实 CardCmd.Transform 或 ModelDb getter postfix, 不等于完整启动/变形验收.

正式证据在 `G:\\omp works\\astra-advice-evidence\\2026-09-14\\binary-recheck.json` 与 `third-review-summary.json`. 当前未操作游戏, 未部署, 未 push. 下一轮优先补真实 getter/transform 调用链, 并保留当前 `astra-advice.md` 未提交状态.

## 2026-09-27 桥接改纯反射, 去除对 AutoAnthony 的编译期硬引用 (b91ea77)

- 背景: 发布件的程序集引用表硬引用了 AutoAnthony, 而本 mod 声明的是软依赖 (未安装时静默失效), 导致未安装 Auto-Anthonyology 的用户在首次触发桥接代码时抛 TypeLoadException.
- 改动: 桥接改为纯反射网关, 未安装时安全降级, 其余行为不变.
- 提交: b91ea77 (本仓 master, 相对本地缓存 origin/master ahead 1; 未联网核实).
- 未验证: 未重新构建, 未运行, 未做未安装 AutoAnthony 的实机反例.

## 2026-09-30 0.2.2 发布打包

- ChaosBridge.json 0.2.1 -> 0.2.2; workshop_upload.vdf 的 changenote 已前置 v0.2.2 说明.
- Release 重建: ChaosBridge.dll 31232 B, SHA256 前 16 位 7397CBAAA7F7A443; 暂存 workshop/content/ChaosBridge/ChaosBridge.dll 与构建产物哈希一致 (staged == build).
- 发布门禁: refresh OK, GuardsOnly 全部通过 (held-back 层 / VDF 引号反斜杠 / 字节上限 / 描述漂移 / Markdown 星号).
- 未推送: 需要新的 Steam 2FA 码; 本轮只备好载荷, 未上传工坊.
- 未验证: 未做未安装 AutoAnthony 场景的实机反例, 未做多人联机验证.
- 本段为 2026-09-30 事后补记 (原始工作由 2026-09-30 凌晨会话完成).

## 2026-10-05 Workshop发布暂存准备

- 本轮仅推送前准备, 未上传Workshop, 未调用SteamCMD/读取凭据/消耗登录冷却, 未写Steam安装或共享mod_configs, 未操作游戏.
- 统一refresh在2026-10-05 UTC+8刷新本仓ChaosBridge暂存, 来源为canonical Release artifact和源码manifest. 本仓后续-Only ChaosBridge -VerifyOnly exit0, 原始命令与输出G:/omp works/.tmp/workshop-prep-20261004-central/r4-real-final-verification-results.json.
- 本仓来源通过不是全量可上传证明. 全量仅Spire1 REBUILD_REQUIRED, 因另一个Forms会话正在改其源码; 正式Spire1 wrapper GuardsOnly在全量provenance拒绝. -Only不豁免正式上传入口的全量检查.
- 复制前备份r4-staging-backup.json, 最终本仓各文件hash在r4-final-seven-payloads.json. 原refresh的freshness在复制后核验, 失败不保证全部staging未写; 本次有效刷新不回填旧包.
- 本轮无新增游戏运行验收. 只精确备份本仓发布暂存与本段日志, 保留已有dirty源码/路径清理/advice删除, 不git add -A. 中央接续入口G:/omp works/Sts/sts2-spire1/docs/CHECKPOINT-workshop-prep-20261005.md.

## 2026-10-26 0.2.3 静态复核: 确定性缺口修复 + README 诚实化

本轮只做静态工作: 未构建, 未部署, 未启动游戏, 未 push, 未改工坊暂存. 复核对象 = HEAD
`b3fc265`(0.2.3 发布实现; 前一个提交 `c5dee43` 只是工坊暂存去掉 pdb). 上文 2026-09-04 段
的三项 PENDING 仍未实机验收; 本轮把能静态闭合的部分闭合, 并给出实机清单.

### 发现(对照反编译 v0.111.0; 逐条引用见 `.tmp/reports-verify/mods/chaosbridge-20261026.md`)

- 规则 B 的引擎事实成立: `ModelDb.cs:120` `AllCardPools => _allCardPools ?? (_allCardPools =
  AllCharacterCardPools.Concat(AllSharedCardPools).Distinct())`, `:140` `AllCharacterCardPools =>
  _allCharacterCardPools ?? (_allCharacterCardPools = AllCharacters.Select(c => c.CardPool))`,
  私有字段在 `:30-32`. 所以"写回缓存字段"是必需的, 代码注释与实现一致.
- 块序与引擎数组字面量一致: `AllCharacters` = Ironclad/Silent/Regent/Necrobinder/Defect
  (`ModelDb.cs:145-152`); `AllSharedCardPools` = 7 个共享池(`:126-135`). 引擎-only 时排序结果
  = 原序, 无原版回归.
- `CardModel.Pool` 对 `ModelDb.AllCardPools` first-wins 并缓存 `_pool`(`CardModel.cs:298-317`).
- `CharacterModel.CardPool` 是 abstract(`CharacterModel.cs:105`) -> 每个角色都有真实 override
  可 patch(与 Spire1 池属性"未 override"陷阱不同).
- 变形去重与 vanilla 同漏斗: `CardFactory.GetDefaultTransformationOptions`(`:170-175`) ->
  `GetFilteredTransformationOptions`(`:177-181`); `Rng.NextItem<T>` 走 T[] 快路径, 非空时只
  消耗一次 `NextInt`(`Rng.cs:289-299`) -> 去重不改变 RNG 抽取次数.
- 无未播种 RNG: `src/` 无 `Random`/`Guid`/`DateTime` 使用; 变形只消费传入的 `Rng`.

### 修复(本轮改动的四个缺陷 + 两处清理)

1. `PoolOrder.Compare` 块 3 曾 `return 0`(保持加载顺序). 同优先级 mod 的出队顺序是
   `PriorityQueue` 堆序且无二级键(`docs/knowledge/sts2/systems/mod-loading.md` 1.5/6.4) ->
   跨机器不稳定. 改为按 `ModelId.Entry` ordinal, 再按类型全名破平.
2. 规则 C 日志取 `HashSet<ModelId>` 枚举首项; 字符串哈希按进程随机化 -> 双端同内容打出不同
   ID. 先按 `ModelId.Entry` 排序再取首项.
3. `AutoAnthonyInterop.IroncladGenChar` 原为 `Enum.ToObject(t, 0)`, 即假设 AA 的
   `GeneratedCharacter.Ironclad == 0`(工作区无 AA 反编译可证). 改为按名解析 + `Enum.IsDefined`
   校验, 失败才回退 0 并打日志.
4. 共享 getter(mod 在基类实现一次 `CardPool`)下 redirect 门按 getter 判定, 提交"最后一个赢":
   Native 角色会静默取消兄弟角色的 redirect, 反过来会把 Native 角色重定向到别人的池, 而注册
   顺序跟 mod 加载顺序. 改为: 前缀门逐角色(`__instance` + `RegisteredModes`), 物理 getter 状态
   只由 `BuildGetterClaims` 的确定性 claimant(Entry ordinal 最小)操作, 兄弟角色只提交身份;
   两个不同 redirect 争同一 getter 时兄弟降级 NATIVE 并打 error.
5. 清理: 删死成员 `Config.RawRunStateActive`/`_lastRawRunStateActive` 与
   `PoolAssignment.MountedRedirectCount`; `ModelDb.CardPool<T>` 反射改为"恰好一个候选才接受"
   (原来 `FirstOrDefault` 依赖反射枚举顺序).

### 静态闭合 / 仍 PENDING

- ① NATIVE 端到端: 静态前提确认(Native 模式零 getter patch; AA 载体 = `GeneratedCharacter.Ironclad`
  按名解析; `StartingDeck` 全程无引用). 实机仍缺"未被 Spire1 桥接管且可选"的 modded 角色.
- ② Colorless 回归: 静态路径确认(`ReplaceColorless` -> 引擎 `ColorlessCardPool`; 门 = AA
  `IsRunActive` + 逐角色已提交模式). 实机待跑.
- ③ MP 双端确定性: 静态论证闭合(配置一致时, 池序/去重/RNG 抽取次数都是跨机器稳定键的纯函数;
  README "Multiplayer note" 已写明三个内容相关开关). 实机双端对局仍 PENDING.
- 文档: README "Verified" 按实际证据重写(旧文把 0.2.0 单种子冒烟当成 0.2.3 结论); DEVELOP 补
  §4 规则 E 与块 3 说明. 本轮无新增实机证据.

### 实机冒烟清单(构建后在有游戏窗口时执行)

前置
- 构建: `NUGET_PACKAGES="G:\omp works\.npm-cache\nuget-packages" dotnet build -c Release`(仓库根). 期望 0 error(本轮未构建, warning 数未记录).
- 部署: `<game>/mods/ChaosBridge/`(`ChaosBridge.dll` + `ChaosBridge.json`). 测试副本可用 `E:/Slay the Spire 2`, `E:/sts2smokeA`, `Sts/_runtime/sts2-test-client-B`.
- 日志: `%APPDATA%\Slay the Spire2\logs\godot.log`; 配置 `%APPDATA%\Slay the Spire2\mod_configs\ChaosBridge.cfg`.
- 必备 mods: BaseLib(>=3.4.5), Auto-Anthonyology, ChaosBridge;另需至少一个 modded 角色(见会话 A).

会话 A —— NATIVE 端到端(需一个本桥接管的可选 modded 角色)
1. 让该角色不被 Spire1 桥接管: 把 `mods/Spire1` 整个目录移出 `mods/`(v0.1 e2e 同款操作, 需授权), 或另装一个 Spire1 不认识的第三方角色 mod.
2. 启动到主菜单, grep `ChaosBridge:` 期望:
   - `deterministic pool order patches mounted and verified (2 postfixes).`
   - `ChaosBridge active (3 From postfixes; ...`
   - `registry scan Applied (`
   - `-> Ironclad activation carrier`
   - `pool mode Off -> NATIVE.`(首次注册该角色)
   - `shared-card audit: clean (` 或带 `ID-scan owner:` 的审计行
3. 用该角色开一局混沌局: 奖励/商店/变形全部来自该角色自己的卡库; 无引擎角色专属卡泄漏; 商店无色区仍出 chaos 无色卡.
4. 变形一次(`PandorasBox` 或 `TransformToRandom`): 同批不出现两张同卡; 日志无 `TransformBatchDedup:` error 行.
5. 存档 -> 退出 -> 读档: 池身份不变. 期望无 `getter state is not provable` / `commit failed` / `fail closed`.
   失败判据: 任何 `ChaosBridge:` error 行; 奖励池混入别的角色卡; 同批变形重复卡.

会话 B —— Colorless 回归
1. 配置 `DefaultPoolMode=Colorless`(或 `PerCharacterOverrides=<ENTRY>=Colorless;`), 重启.
2. 重复会话 A 第 2-5 步; 期望多出 `pool mode NATIVE -> COLORLESS.`, 奖励/变形走 AA 生成无色池(与 v0.1 同观感).
   失败判据: 角色拿到别人的角色池(说明门未生效)或日志 `refusing to transition it`.

会话 C —— MP 双端确定性(两份测试副本)
1. 两端同 mods / 同 ChaosBridge 配置 / 同游戏版本; 房主用 bridged 角色开混沌局, 另一端加入.
2. 同种子、同样操作(各变形 3 张、各开一次商店).
3. 期望: 两端卡框/池/变形结果一致; 两端日志 `deterministic pool order applied (N custom pools sorted)` 的 N 相同, `shared-card audit` 行逐字相同.
   失败判据: 任一审计行不同(仍有未排序来源)或变形结果不同.

### 未做 / 风险

- 未构建, 未运行, 未 push, 未改工坊暂存; 若要发布本轮改动必须重新构建并刷新暂存(当前 `workshop/content/ChaosBridge/` 仍是 0.2.3 旧载荷).
- 共享 getter 的"两个不同 redirect"分支只有 fail-closed 降级, 未做实例级多 prefix 复用; 真遇到这种角色包再设计.
- `TransformBatchGate.HasGate` 只比对 `PatchMethod` 不校验 owner(同程序集方法, 风险可忽略, 未改).

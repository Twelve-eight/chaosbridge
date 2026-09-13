## 第三轮复审 (2026-09-14)

当前隔离构建 exit 0, 3 warning/0 error. DEVLOG 记录上一轮已将 batch depth 和 provenance 改为持久字段,并修复过一次因 comparator 重入导致的栈溢出. 本轮未重新运行当前 DLL 的去重/排序 fixture,未启动游戏,所以不能把历史修复声明升级为本轮 REPRO.

当前交付状态: CB-1/CB-2/CB-3 的源码意图已有后续修复记录,但空 batch 第一张,嵌套异常恢复,外来共享池排序和加载顺序仍应以当前二进制逐项复验. 不把构建成功或历史"真机验证"移作当前证据.

### P2 CB-2 仍开放: nested batch 会清掉 outer state

`TransformBatchDedup.BatchBegin` 在已有 set 时保留同一集合, 但 `BatchEnd` 无条件把 `ActiveBatchExclusions` 设为 null. 当前 probe 的 `outerLostOnInnerEnd=true`. 单线程顶层 `CardCmd.Transform` 当前首个 await 前同步完成采样, 所以不能把此扩大成已经确认的 async 失效; 但注释声称嵌套安全不成立. 需要显式 depth/previous-state ownership, 并按真实嵌套/异常路径验收.

### P2 CB-3 仍开放: comparator 丢 provenance

`PoolOrder.Reorder` 在 `:114-127` 得到 character provenance, 但 `Compare` 在 `:160-164` 以 `BlockOf(..., null)` 重算. 当前 probe 仍得 `contextualBlock=3`, `actualComparatorBlock=1`, foreign pool 排在 vanilla shared pool 之前. 排序必须消费同一 provenance/key, 再复验缓存回写和 duplicate-id winner.

### 其他边界

第一张记录问题只在当前 DLL fixture 中证明, 未做真实 Pandora 多卡变形或双端. 当前隔离构建结果与证据见 `../astra-advice-evidence/2026-09-13/`.

## 目标边界

当前 v0.2 默认 Native 模式是让 modded 角色保留自己的卡库, AA 无色池等其他能力照常工作. 这不是为每个角色新增 AA 随机生成角色. 旧文档 "AA 无任何扩展点" 已落后于当前官方 Watcher 扩展 API, 但这不构成擅自重写产品的理由.

自有角色池身份, 卡牌 Pool 反查, 变形采样, 显示卡框是四个相关但不同的契约. 不要只改 Character.CardPool 就宣布它们都解决.

## P1 CB-1: 批量变形去重永不启动

位置: `src/TransformBatchDedup.cs:66-78,89-109`.

BatchBegin 创建空集合; DedupSample 在 Count==0 时 return true; 没有 postfix 记录原版选中的卡. 唯一 Add 位于永远进不去的非空支路.

REPRO: 调真实 BatchBegin, 再连续 12 次 DedupSample, vanillaCalls=12, rememberedResults=0. 因 guard 立即返回, 无需伪造 CardModel/Rng, 也不会误把 mock 行为当真游戏采样.

建议最小修法应区分 "没有 batch" 与 "有 batch 但尚未选第一张". 第一张也必须进入统一记录路径. 可用原版 sampler + result recorder, 或在有效 batch 内统一过滤/选取; 保留原 RNG 流/候选顺序, 不用 Random.Shared 或重试抽到不重复为止.

验收: 单张变形与原版相同; 小池足够时一批无重复; 不同原卡各自合法候选; 耗尽有显式策略; 两端同 seed 候选序/结果一致. 不只验证 HashSet 变成非空.

## P2 CB-2: 当前 async/嵌套边界的注释不成立

Harmony finalizer 在 async 方法返回 Task 时运行, 不会自动等 Task 完成. ThreadStatic 也不等于 async-local.

但不要因此直接把 CB-1 改为 "所有 batch 已在 await 后失效": 当前引擎 CardCmd.Transform:377-406 在首个 await 之前同步选完所有 replacements, 首个 await 在 :447. 因此顶层原生批量采样恰好发生在 finalizer 前. 这是读完整调用链后的精确结论.

嵌套当前逻辑仍有问题: BatchBegin 不建 owner/depth token, BatchEnd 无条件清空集合; 嵌套内层会清掉外层. 后续 mod 在异步 continuation 里新建采样也不受正确作用域保证.

建议只建立实际需要的作用域, 显式保存/恢复 previous batch 或 owner/depth; 若要跨 await, 需要真正的上下文与 Task wrapper. 不要笼统换 AsyncLocal 就结束, 它的设置传播方向也要验证. 注释不要承诺不存在的嵌套安全.

## P2 CB-3: 排序计算出 provenance 却没传给 comparator

位置: `src/PoolOrder.cs:114-136,160-170,197-212`.

Reorder 取 characterPools 来区分自定义角色池(block 1)与外来共享池(block 3), 但排序用 Compare; Compare 内两次 BlockOf(..., null), 所有未知池又都变成 block 1.

REPRO: 非角色的测试池, 带空 provenance 集合判 block 3; 实际 comparator 判 block 1, 且排在官方 Colorless 之前.

建议整个排序使用同一份已解析 provenance/排序 key, 审计 owner verdict 也用它. 稳态 cache identity 快路径保留. Block 3 没有稳定键时明确保序, 不能误放到所有共享池前.

验收: 五个原生角色池相对序不变; 角色自定义池按 id 排; 官方共享池相对序不变; 外来共享池在指定区块; 重复卡 ID 的 winner 与实际 CardModel.Pool 一致; 切换 mod 加载序仍一致.

## P1 CB-4: 配置只在首次扫描/挂载时生效, 不能被晚到同步纠正

位置: `Registry.cs:32-41,59-99`; `PoolOrder.cs:42-58`; `PoolAssignment.cs:18-43`.

- EnsureScanned 永久 _scanned=true, 以后换角色设置不重新扫描.
- 已注册类型直接 continue, 不撤销 Off/Native/Colorless 的既有补丁.
- 非 Native 用不同固定 prefix 对应 mode, 配置后来改变不会改变被安装的函数.
- DeterministicPoolOrder 在 initializer 判一次, false 时甚至不安装补丁.

因此配置静态属性改值或 MpConfigSync SetValue, 不会可靠改变真实池行为. 下一局同进程也可能继续第一次的配置.

建议明确为启动期设置并在联机前校验, 或重建为运行期读取已冻结的每局 mapping, 不在每次新局重复堆 patch. 一套 getter patch 加实例/类型判断, 配置解析与内容扫描分离. 不允许 UI 显示 Off 而角色仍被旧注册表激活.

验收: Native -> Off -> Colorless, 两个连续局, 改 per-character override, 同时两个角色; 校验 From 返回, getter, 变形候选, 旧补丁数量不增长.

## P2 CB-5: 继承 getter 与第三方兼容归属

PoolAssignment 的替换 prefix 没有 __instance 守卫. AccessTools.PropertyGetter 可能返回共享基类实现; 给某一个子角色配置 Colorless 可能影响所有继承该 getter 的角色. 本轮没有实例化第三方共享 getter 的游戏角色, 此项是 SOURCE 风险, 不是已实机发生.

Registry 只要 getter 有任意 Harmony patch 就放弃, 不分日志/视觉补丁与真正池接管. 这会过度跳过合法角色. 不建议直接覆盖别人: 应识别实际已有 bridge/官方 profile, 明确让位, 并输出可解释原因.

验收: 两个共享基类 getter 的角色, 只给一个配置覆盖; 另一个不得受影响. 官方 AutoAnthonyWatcher presence 有/无各测; 已有无关 postfix 不应使兼容功能悄悄消失.

## 维护与发布建议

- .tmp/interop-refs/AutoAnthony.dll 是编译参考, 不是实时工坊证据. 当前 AA 已有扩展 API, 需记录编译与实际 DLL hash/接口.
- manifest 说 AA 缺席时无效果, 但 PoolOrder/TransformBatchDedup 在 #if 外始终安装. 要么更正说明, 要么明确 gating, 不用文案假装无副作用.
- _applied/HookApplied 在查到有效目标前就置位的逻辑要检查. 失败状态不应当作成功永久缓存.
- pool identity 修复不要扩成 runtime 动态模型类型注册框架; 当前问题用明确排序/映射/作用域即可解决.

## 推荐顺序

CB-1 的真实去重 -> CB-3 正确池 provenance -> CB-4 每局配置契约 -> CB-5 作用范围 -> CB-2 异步/嵌套边界验证. 每次同时确认 Native 默认路径不被扩大修改.

证据: `../astra-advice-evidence/2026-09-12/probe-results.json`, transform-dedup-empty-set 与 pool-order-foreign-provenance. 代码审查已排除 "看见 async 就认为 top-level sampling 必然在 await 后" 的误报, 后继模型不要又绕回去.

## 附录: 先追第一次状态转移, 再追稳态

通用流程见 [总建议附录](../astra-advice.md).

- **集合第一次怎么变非空?** 对去重/缓存/去重请求表先手算第一次和第二次调用. 若唯一 Add 藏在非空分支, 无论后面过滤多正确都没有起点. 不用预填集合的测试绕开它.
- **判据算出来后谁真正消费?** 排序前得到 provenance, 不代表 comparator 使用它. 沿参数追到最终比较/采样, 检查 helper 是否重新以默认值推导, 把信息又丢掉.
- **全局 latch 的成功含义是什么?** `_scanned/_applied` 是尝试过, 还是成功建立了当前配置所需状态? 它若活一整个进程, 第二局/配置变化/晚加载依赖时应发生什么?
- **作用域是实例还是方法声明?** 两个角色可以共享同一基类 getter, patch 一个 MethodInfo 可能影响两者. 用一个应改变和一个不应改变的兄弟实例确认边界.
- **async 要按真实暂停点分析**. 先标记第一个未完成 await, 再判断 ThreadStatic/finalizer 的生命周期. 不凭关键词报警, 也不把顶层当前恰好同步的事实扩成嵌套/未来异步一定安全.

最短复验: 空 batch 两次选牌 -> 候选耗尽 -> 内外 batch 所有权恢复 -> 外来共享池与角色池排序 -> 同进程第二局改映射 -> 共享 getter 的非目标角色不变. 各步保持原 RNG/合法候选约束, 不靠无限重抽实现去重.

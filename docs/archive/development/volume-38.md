# 开发历史卷 38

## 1.0.5 偷窃遭遇保牌保钱修复与 C# `HotKernel` 16 项语义对拍收口

- **偷窃遭遇资源保护（`PreserveResources`）全链路闭环**：
  - **权威路由（`InCombatRustKernelEligibility`）**：将偷窃类遭遇（`ThievingHopper`、`GremlinMerc`／`FatGremlin`）及任一非空 `TheftPolicy` 统一路由至 C# `HotKernel`，避免 Rust 内核跳过偷窃逃跑约束。
  - **中盘重捕与已逃跑对账（`HotRootBuilder`）**：第 2 回合起重新捕获战斗根时，完整导入 `ThieveryPower` 累积偷金（`Aux0`）、`HeistPower`、`SwipePower`（已偷牌）并结合 `EscapedCreatures` 与房间 `PlayerMapPointHistoryEntry` 对账已逃跑盗贼失窃资产。
  - **搜索排优与展开对齐（`HotEvaluator` / `HotBeamRetention` / `HotParallelExpander` / `HotRolloutEvaluator` / `HotSearchCoordinator` / `HotNodeArena` / `HotPotionPolicy`）**：在 `PreserveResources` 下严格以精确 `DeathSaveUseCount` 先于 `TheftLoss` 排序，并将逃跑胜利严格置于无损持续追杀分支之下；Rollout Pilot A 切换至非致死击杀盗贼策略，并在必要时准入智能药水保赃；致死或需消耗免死时保留保活放走，且 `LetEscape` 维持最低战损优先。
  - **端到端策略验证（`StrategyPolicyVerifier`）**：新增 Suite E（`E0`–`E5`），覆盖 `ThievingHopper`（`PreserveResources` 及 `DOP=1/4` 确定性、致死保活、`LetEscape`、药水保赃）、`GremlinMerc`／`FatGremlin` 对比与中盘 Turn 2+ 重捕（`SwipePower`／`ThieveryPower`／`HeistPower`／已逃跑 `FatGremlin`）。
- **C# `HotKernel` 战斗语义与原版对拍修复（16 项，保持 `rust/` 零改动）**：
  - `WhisperingEarring` 首回合 Vakuu 自动出牌（先扣资源后 `AutoPlay(skipXCapture: true)`、`VakuuCardSelector` 确定性选牌与抽牌堆 `CardSelectCmd.FromCombatPile` 排序）。
  - `PaelsLegion` 与 `Vambrace` 改为 `AfterModifyingBlockAmount`（最终格挡 `> 0` 时锁存），修复禁格挡下空耗。
  - `ModifyPowerAmountGiven` 两阶段排序：先执行全部加法修正（`SneckoSkull +1`）再执行乘法修正（`UnsettlingLamp ×2`、`RuinedHelmet ×2`）。
  - `AfterDeath` 按原版 `CombatState.IterateHookListeners` 拆分为阶段 1 玩家侧与阶段 2 非玩家侧（含 `PendingDeathContinuation`、死亡敌位回收与 `HotContinuationStamp` 槽位命名修复），修复 `Axebots`（`StockPower` 先于 `ImpaledPower`）、`WaterfallGiant`（`SteamEruptionPower` 濒死复活保 Power 及 `PoisonPower` + `Accelerant` 脱离实例递减）、`TestSubject`（`AdaptablePower`）、`CrabRagePower`、`RavenousPower`、`ImpaledPower` 存活检查与 `Aeonglass` 规范怪物 ID 解析。
  - `Expose` 先快照易伤层数再派发 `AfterBlockBroken`；`ToricToughness` 高精度百倍尾数防溢出与按规范 `HotPowerId` 回合初触发；`DampenPower` 清除后 `Feed`／`Rampage`／`Catastrophe`／`Maul`／`GlassKnife`／`Claw` 实时重算与 `DingyDagger` 升级差值；`Thrash` 与计算变量防溢出；`CalamityPower` 等 7 项出牌前快照条件消费及超 128 张堆分配；`LoseMaxHp` 先算未夹紧扣血触发免死再夹紧 `MaxHp >= 1`；离线宿主首回合即终局等待修复。

测试证据见[测试卷 38](../testing/volume-38.md)。

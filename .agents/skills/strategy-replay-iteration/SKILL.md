---
name: strategy-replay-iteration
description: Iterate and validate CombatSolver player-beat corpora, potion opportunity-cost policies, and out-of-combat growth strategies using OfflineSearchHarness and Vast.ai cluster runners.
---

# Strategy & Replay Corpus Iteration

针对“玩家击败求解器”真实语料、药水省血/奖励抵扣策略或局外成长（如金币、MaxHp 成长、特定遗物计数、小偷遭遇等）进行策略调优时使用本指南。

## 1. 核心数据与策略入口

- **仓库内置策略夹具**：位于 `coverage/corpora/strategy/`（含 `p0.json`、`p2.json` 与 `roots/`），配套 `OfflineSearchHarness.exe --verify-strategy-policies` 验证全部 31 项端到端策略合同（局外成长、成长开关、卡遗物/肉块、偷窃遭遇 Suite E 与 `BrightestFlame` 等）。
- **Vast.ai 玩家击败语料**：真实玩家优于求解器的 `PB-*` / `M1X-*` 语料统一托管在 Vast.ai 集群 `/workspace/cs-bench/corpora/player-beat-solver/`（经 `tools/search/vast_runner.py` 调度 `touchstone` 与 `full219`，不在本仓库存放大体积玩家包）。
- **策略实现层**：
  - `src/HotSearch/HotPotionPolicy.cs`：药水机会成本、`BLOOD_POTION` 按 `MaxHp` 动态估值、可配省血阈值（默认 9 HP）、战斗掉药净抵扣，以及**战斗中生成药水（如混沌药水）在受限预算或强制饮用时的规划支持与玩家自定义药水阈值覆写**；
  - `src/HotSearch/HotEvaluator.cs`、`src/HotSearch/HotRouteQuality.cs`、`src/HotSearch/HotRolloutEvaluator.cs`、`src/HotSearch/HotSuffixLns.cs`：长远血量/成长/斩杀、回合边界 Rollout 与中后盘后缀精炼；
  - `src/Search/`：`GrowthPolicy.cs`、`GrowthOpportunityPolicy.cs`、`PotionUsePolicy.cs`、`RelicCounterPolicy.cs`、`ActEndingBossPolicy.cs`、`TheftEncounterStrategy.cs` 等策略配置。

## 2. 推荐迭代闭环（Vast.ai 优先 + 禁 `1w` + 本机轻量保护）

- **本机仅做秒级构建、策略自检与单包剖析**（游玩期编译加 `-m:2`，单包搜索限 `--dop 2`）：
  ```powershell
  # 1) 控核编译
  dotnet build CombatSolver.csproj -c Release -m:2 -p:CopyModOnBuild=false
  dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -m:2

  # 2) 策略端到端合同自检（31/31）
  OfflineSearchHarness.exe --verify-strategy-policies

  # 3) 单条样本深度剖析（定位剪枝、估值还是预算原因；可设 OFFLINE_HARNESS_TRACE_SEARCH_MEMBERS=1）
  OfflineSearchHarness.exe --replay-bundle <sample-zip> --dop 2 --dump-diff .local/tmp/pb-diff.json
  ```
- **批量玩家语料与全量黄金集一律走 Vast.ai 192 核分片（`16–40w × dop 4`，严禁本机 `--dop 8` 跑全量语料，严禁 Vast.ai 用 `1w` 串行）**：
  ```powershell
  # 1) 探索试筛：39 场试金石（pbs0x + m1x，16w × dop 4，~35–50s）
  python tools/search/vast_runner.py touchstone --workers 16 --dop 4 --slot <slot>

  # 2) 正式终验：219 场全量黄金集（corpora + choices + m1x + pbs0x，24–32w × dop 4）
  python tools/search/vast_runner.py full219 --workers 24 --dop 4 --slot <slot>

  # 3) 反重算与确定性门禁
  python tools/search/vast_runner.py gates-dop8 --slot <slot>
  python tools/search/vast_runner.py soak --fights 200 --seed 4026 --pool high-risk --profile Medium --workers 32 --dop 4 --slot <slot>
  ```

## 3. 评测口径与必检项

- **核心指标**：成对 A/B 对比优先核查 **`vs_player_canonical_v`**（规范化经济价值差）与 **`ready_stamp_matched=True`**（确认与玩家样本同起点有效对比），确保 Holdout 集零退步、总胜场不降（0 胜转败）且无新增非计划重算。
- **先查因再调参**：先区分样本是在候选中被截断（束宽/深度/分支上限），还是进入了候选但评分输给了更保守/短视路线（估值权重、药水折损或成长系数）。
- **药水策略专项核对**：改动 `HotPotionPolicy` 时，同步核对战斗中生成药水（含受限药水预算与强制饮用混沌药水）是否可正常入规划、以及生成药水是否继续遵守玩家自定义阈值覆写。
- **防过拟合**：`touchstone` 过线后必须跑通 `full219`（含 `dev`、`holdout` 与通用真实根 `corpora`）及 `soak` 门禁，不在少数样本上硬编码特例。

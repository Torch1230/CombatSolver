---
name: search-performance-optimization
description: Tune or optimize CombatSolver's HotSearch planner, evaluator, pruning, beam retention, rollout evaluation, suffix LNS, potion policies, or parallel search runtime latency.
---

# Search Performance & Quality Optimization

调整搜索质量、求解速度、束宽/节点配额、转置去重、后缀精炼、局面评分或药水/成长策略时使用本指南。**一切调优以 Vast.ai 成对 A/B 对比和实测数据为依据，遵循快慢双轨，不做盲调与局部过拟合。**

## 1. 模块边界（`src/HotSearch/` + `src/Search/`）

| 文件 | 职责 |
| --- | --- |
| `src/HotSearch/HotSearchCoordinator.cs` | 多配置搜索入口、单束/多束编排、药水梯度尝试与时间/节点预算控制 |
| `src/HotSearch/HotParallelExpander.cs` | 确定性多线程扩展与归并（严格保证 `DOP=1 == DOP=N`） |
| `src/HotSearch/HotBeamRetention.cs` | 束宽筛选、局部多样性保留与跨回合前沿收敛 |
| `src/HotSearch/HotSuffixLns.cs` | 后缀局部邻域精炼（LNS），在主束收敛后针对中后盘关键回合做局部深化 |
| `src/HotSearch/HotEvaluator.cs` / `HotRouteQuality.cs` | 分支局面评分与最终路线比较（含掉血、击杀、成长与药水净值） |
| `src/HotSearch/HotRolloutEvaluator.cs` / `HotEndTurnRiskEvaluator.cs` | 回合边界 Rollout 前瞻与结束回合即时风险评估 |
| `src/HotSearch/HotTranspositionTable.cs` / `HotNodeArena.cs` | 开放定址转置支配表与节点/状态池化复用 |
| `src/HotSearch/HotPotionPolicy.cs` | 药水使用机会成本、血瓶 MaxHp 折算、省血阈值（默认 9 HP）、生成药水规划与奖励抵扣 |
| `src/Search/*.cs` | 轻量只读策略快照与权重 DTO（`SearchPolicySnapshot`、`SolverSearchProfile`、`SolverWeights`、`GrowthPolicy`、`PotionUsePolicy`、`RelicCounterPolicy`、`ActEndingBossPolicy`、`TheftEncounterStrategy`） |

- **成员级诊断追踪**：离线剖析单场搜索为何被截断或超时，设置环境变量 `OFFLINE_HARNESS_TRACE_SEARCH_MEMBERS=1`（保留命令行 `--dop`），输出各搜索成员的束宽、停止原因、节点数、当前最佳路线净值与进程累计峰值 RSS。

## 2. 核心不变量

- **严格多线程确定性**：无论调整任务切片、转置支配、后缀 LNS 还是归并逻辑，`DOP=1` 与 `DOP=8` 必须产出一致路线与评分。
- **零托管热路径分配**：扩展循环内只操作值类型状态，复用 `HotNodeArena`、`PackedStateArena` 与 `HotExecScratch`，避免在 `HotSearch` 中引入列表/字典分配或 `MegaCrit.Sts2.Core.Models`、`SolverSettings.Current`、`Entry.Logger` 依赖。
- **职责不越界**：`HotEvaluator` 专注局面估值，`HotBeamRetention` 专注前沿裁剪，`HotSuffixLns` 专注后缀精炼，`HotSearchCoordinator` 专注预算编排，避免把特例硬编码塞进统一排序里。

## 3. 快慢双轨 A/B 验证工作流（Vast.ai 优先 + 禁 `1w`）

所有多用例基准评测统一由 `tools/search/vast_runner.py` 调度至 Vast.ai 192 核集群（默认 **`16–40w × dop 4`**），**严禁在本机游玩期跑 `--dop 8` 全量语料或压测，严禁在 Vast.ai 使用 `1w` 串行**（工具内置 `--workers < 4` 硬拦截；完整离线子命令见 [OFFLINE_SEARCH_HARNESS.md](../../../docs/OFFLINE_SEARCH_HARNESS.md)）。

### 探索试筛轨（35–50 秒快筛，小步快跑）

```powershell
# 1) 本机秒级构建与结构轻检（游玩期统一带 -m:2）
dotnet build CombatSolver.csproj -c Release -m:2 -p:CopyModOnBuild=false
dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -m:2
OfflineSearchHarness.exe --check-hot-layout

# 2) Vast.ai 39 场试金石快筛（pbs0x + m1x，16w × dop 4，~35–50s）
python tools/search/vast_runner.py touchstone --workers 16 --dop 4 --slot <slot>
```

- 依据自动生成的 `compare_report.txt` / `compare_summary.json` 重点核查 **`vs_player_canonical_v`**（规范化经济价值差）、**`ready_stamp_matched=True`**（同起点有效对比）、总胜率、战损与 `p90` 延迟；有效即继续迭代，无效立即放弃，不走重型审批。
- 需要单场深度剖析时，本机仅针对单个问题包执行 `OfflineSearchHarness.exe --replay-bundle <zip> --dop 2`（配合 `OFFLINE_HARNESS_TRACE_SEARCH_MEMBERS=1`），输出隔离至 `.local/tool-tasks/<task>/`。

### 正式合入轨（合入 `main` 或发版前收口）

```powershell
# 1) Vast.ai 219 场全量黄金集（corpora + choices + m1x + pbs0x，24–32w × dop 4，Holdout 0 退步）
python tools/search/vast_runner.py full219 --workers 24 --dop 4 --slot <slot>

# 2) 全套确定性/策略/导入/覆盖门禁（含 --verify-hot-parity --dop 8 与 --verify-strategy-policies）
python tools/search/vast_runner.py gates-dop8 --slot <slot>

# 3) 整场反重算部署压测（确认路线变化不会导致实机部署重算上升）
python tools/search/vast_runner.py soak --fights 200 --seed 4026 --pool high-risk --profile Medium --workers 32 --dop 4 --slot <slot>

# 4) 本地独立单测 + 增量 Diff-First 异构外审（统一使用 codex::gpt-6.2-sol）
python -B tools\testing\run-independent-checks.py
```

- **主评测口径**：所有质量对比优先认准 `ready_stamp_matched=True` 下的 `vs_player_canonical_v`、Holdout 集零退步、总胜场不降（0 胜转败）、0 硬错 / 0 非计划重算 / 0 选牌错配以及延迟不恶化。
- **反 `1w` 与并发铁律**：多用例一律走 `vast_runner.py` 按 `16–40w × dop 4` 占用 1–2 个 64 核 Band（`flock` 自动互斥），绝不开 `1w` 慢跑；多个 Agent 本机并跑轻检时先串行构建一次、单进程不超 `--dop 2`、产物隔离在 `.local/tool-tasks/<task>/`。

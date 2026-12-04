# CombatSolver Wave 6 — Mac → Windows 交接作战手册（`a07ff109`）

> **用途**：供 Windows 端秒级接棒 Mac 端过夜冲刺完成的 Wave 6 成果（15 个纯 C# 干净提交，`a98009c3..a07ff109`），衔接后续 **Windows 实机/无头验收、Stage 4 减法重构、剩余 4 场 0.x 落后局攻坚或 `1.0.8` 准备发版**。
> **文档合规提示**：本文件位于 `docs/archive/performance/`，文中所有仓库与 `.local/` 路径均采用反引号纯文本（不含任何相对 Markdown 链接），已通过 `python3 tools/inspection/verify-documentation.py`。

---

## 1. 切回 Windows 快速接棒（0 踩坑）

### 1.1 同步代码（Mac 尚未执行 `git push`！）
遵照「绝不擅自 `git push`、改版本号或打标签」红线，Wave 6 全部提交当前仅位于 Mac 本地 `main` 分支（领先 `origin/main` 16 个提交：15 个 Wave 6 代码提交 + 本交接文档提交）。

1. **在 Mac 上推送至远端**（切机前执行一次）：
   ```bash
   cd /Users/torch/Documents/CombatSolver
   git push origin main
   ```
   *(注：Mac 上还保留了一个旧 2026-09-18 本地未提交文档草稿暂存 `git stash list` -> `stash@{0}: pre-1.0.7-local-docs-backup`，与 Wave 6 无关，无需带去 Windows。)*
2. **在 Windows 上拉取并确认基线**：
   ```powershell
   git pull --ff-only origin main
   git log -n 18 --oneline
   git diff a98009c3 -- rust/   # 必须为空（纯 C#，未触碰 rust/）
   ```
   - `CombatSolver.csproj` 版本仍为 `1.0.7`（未改版本号、未打标签）。
   - Mac 端零工作区脏文件、临时 worktree `/Users/torch/Documents/cs-wt` 已彻底清空。

### 1.2 Vast.ai 远端终验产物与槽位现状
- **连接**：`root@217.171.200.22:37590`，当前 **0 后台基准进程**，负载 `1.11`，磁盘余 `141G`，`/dev/shm` 余 `251G`；`/workspace/deckprofiler/` 全程零触碰。
- **保留的 Wave 6 终验资产（已清理 20 个中间实验槽位）**：
  - 终验隔离槽位：`/workspace/cs-bench/slots/w6_final/`（含 `portable/`、`repo_mirror/`、`runs/w6_final_219/`、`runs/w6_final_ts/`、`runs/w6_final_gates/`）
  - 顶层归档直拉包（与 `task_wave45_final_219.tar.gz` 同口径）：
    - `/workspace/cs-bench/task_w6_final_219.tar.gz`（219 场全量终验）
    - `/workspace/cs-bench/task_w6_final_ts.tar.gz`（39 场试金石终验）
- **终验产物 SHA-256（`a07ff109`，远端 `w6_final` 4/4 核验一致）**：
  - `CombatSolver.dll`：`0723988d05cd01bd3e7a6eecbe5cbfc00dabc47b5b97fc3aeff40dba8e3e8822`（`w6_final` 构建）；Mac 本地 `main` 重编产物：`bdcac282aee7de1161d1b1a956fc17d274fd92830adee5b3c9f7e2b3f1981502`
  - `OfflineSearchHarness.dll`：`38dc5b399cf03be8eb2848ce000872392e86fb03de015755329b474322d468ed`（`w6_final` 构建）

---

## 2. Wave 6 完整战绩演进（Vast.ai `Medium / 15s / Coordinator / Smart / 24w×dop4`）

| 指标切片 | `1.0.6` (`06b87b28`) | `1.0.7` (`5b5e2768` / `effb082a`) | **Wave 6 (`a07ff109` / `w6_final_219`)** | 较 `1.0.7` 变化 |
|---|---:|---:|---:|---|
| **总胜场 / 硬错 / 重算** | `197/219 (90.0%)` / 0 / 0 | `207/219 (94.5%)` / 0 / 0 | **`211/219 (96.35%)` / 0 / 0** | **+4 胜（`0 W→L`）**，墙钟 `342.49s → 339.86s (-2.63s)` |
| **`0.x` 全量 135 场** | `131/135 (97.0%)` · 均损 `17.04` · `69.6%` | `134/135 (99.3%)` · 均损 `12.93` · 均 V `-11.98` · `85.9%` | **`135/135 (100.00%)`** · 均损 **`11.99`** · 均 V **`-10.45`** · **`88/35/12 (91.11%)`** | **+1 胜（全胜！）**，均 V **`+1.53`**，`+5.18 pp`（`28 优 / 103 平 / 4 退`） |
| **`0.x` 同起点 98 场 (`ready=True`)** | `95/98` · 落后 `28` (`71.4%`) | `97/98 (99.0%)` · `61/27/10 (89.8%)` · 均损 `12.23` · 均 V `-11.62` (净超 `+4.73`) | **`98/98 (100.00%)` · `66/28/4 (95.92%)`** · 均损 **`11.44`** · 均 V **`-10.43`**（净超 **`+5.92`**） | **+1 胜（全胜！）**，落后 **`10 → 4`（`+6.12 pp`）**，均 V **`+1.19`** |
| **`0.x` Holdout 同起点 (31)** | `31/31` · 落后 `9` (`71.0%`) · 均损 `13.06` | `31/31` · `21/8/2 (93.5%)` · 均损 `9.32` · 均 V `-9.82` | **`31/31 (100.00%)` · `22/9/0 (100.00%)`** · 均损 **`8.68`** · 均 V **`-8.94`** | **0 落后！全 41 场 Holdout `8 优 / 33 平 / 0 退`（`97.56% >= 人类`）** |
| **`1.x` (`miaovps`, 49)** | `32/49 (65.3%)` · 均 V `-26.96` | `38/49 (77.6%)` · `38/3/8 (83.7%)` · 均 V `-13.64` | **`41/49 (83.67%)`** · **`41/1/7 (85.71%)`**（38 场同胜均 V `-16.04 → -16.09`） | **+3 胜（`M1X-32`/`M1X-34`/`M1X-46`，`0 W→L`）** |
| **`corpora` (18) / 零损局延迟** | `17/18` | `18/18` · `dev-10 3049ms` · `holdout-00 4297ms` · 墙钟 `194.33s` | **`18/18`**（`dev-04 +5.00V`）· `dev-10` **`2461ms (-19.3%)`** · `holdout-00` **`2728ms (-36.5%)`** · `holdout-01/02/03` 全提速 · 墙钟 **`191.68s`** | 4 场非满时 Holdout 全提速，墙钟 **`-2.65s`** |
| **`choices` (17)** | `17/17` | `17/17 (100%)` · p50 `21.9ms` · p95 `184.0ms` | **`17/17 (100%)`** · p50 `23.8ms` · p95 **`167.9ms`** · 墙钟 `6.45s` | 100% 全优，p95 降 `16.1ms` |

### 已通过门禁（`a07ff109` 全绿）
- **本机 Release `/warnaserror`**：`CombatSolver.csproj` + `OfflineSearchHarness.csproj` 0 警 0 错。
- **静态与单测**：`python3 tools/testing/run-independent-checks.py` **7/7 PASS**；`python3 tools/inspection/verify-documentation.py` **533 文件 0 错**；`verify-refactor-boundaries.ps1` 全部 10 项边界规则程序化审计 **0 违规**；`rust/` 0 改动。
- **Vast.ai 远端全门禁（`w6_final_gates`）**：
  - `--check-hot-layout`：**9/9 PASS**（`128 ms`，`FixedCore=1128 B / Total=17256 B`）；
  - `--verify-strategy-policies`：**5/5 套件、31/31 项 PASS**（`16.28s`）；
  - `--verify-hot-parity --dop 8`：**ALL GATES PASSED（0 失败）**——Gate A `19/19`、Gate B1 `246/246`（6 角色含 Fool）、Gate B2 `DOP=1==DOP=8` 严格一致 + `15s/30s/60s/180s/600s` 前缀单调 + `CoordinatorStage4 w960=True` + `SuffixLNS`、Gate C **`0.0 B/step`**, `0.61 us/step`, **`1,646,649 trans/s`**。

---

## 3. Wave 6 逐波 Commit 链（`a98009c3..a07ff109`，15 提交）

| # | Commit | 概要与职责 | 核心收益 |
|---:|---|---|---|
| 1 | `ab397b37` | `nextTurnCandidates` 回合内有界修剪 + 跨压缩 TT 句柄重定位/指纹保活 + 未胜局早触达 Wave 5 | `PB-071` 拷贝量 **49× 下降**、`PB-086` **19.5× 下降**、`packedCap` 清零 |
| 2 | `cbbc6319` | `HotSuffixLns` 接入 Wave 5 Retention、`noExtraPaid` 扩至 T1–T4 与后置多锚点精修 | `PB-091 +8.00V`、`PB-038 +1.75V` |
| 3 | `d04153d0` | 通用战内升级价值估值与先抽后升 Rollout 排序 | **`PB-052 +11.00V`（`Behind → Beat`）** |
| 4 | `af99c9ca` | `SteamPhase 0/1/2` 瀑布巨兽评估/Rollout/Turn-1 `protectBossOffense` 与 `+2T` 结算缓冲 | **`M1X-32 L→W`**、`M1X-22 +0.70V`、`PB-077 -4T` |
| 5 | `2005bcdc` | 知识恶魔诅咒权重重平衡 + `Sloth` 限牌感知 + `InfestedPower` 待生血量平滑 + `RunEnding` 救火减权 + 无损死 0 药跳过 | **`PB-104 +7.60V`（`Behind → Tied`）**、`M1X-34 +8.05V` |
| 6 | `f3913c36` | 将推测性多锚点 Suffix 作业后移至 W960 后防饥饿 | 恢复 `PB-052 +11.00V` 与五路无损叠加 |
| 7 | `15d77a8e` | 消除 Rollout/ChoiceProbe `MonsterLogs` COW 分配（`-99.99%`）+ Live-Only 拷贝 + `ChoiceProbe`/Rollout 两层只读缓存 + 单遍动作枚举 + 动态窃取 + 局部性束排序 | 15s 节点吞吐 **+29%~+69%**，Rollout 分配 `396 MB → 0.05 MB`（0 Gen2 GC） |
| 8 | `fb6d0033` | 分阶段高扇出选牌筛选（`ChoiceScreeningTier`）+ Stage 4 隔离 `RunEnding` 非致死血权通道 | **`PB-083 L→W`（0.x 唯一败局翻胜）**、**`PB-071 -0.40 Beat`**、`PB-085 +12V`、`PB-091 +11V`、`PB-075 +9V` |
| 9 | `651dfb6b` | 高战损 Boss `DesperateRescue W480 (noRoll)` + 零伤单药隔离 | `PB-097 +2.00V`，与 P4A × P5A 协同将 `PB-083` 推至 `15h/0p -5.25` |
| 10 | `30f6f62e` | 通用 `MaxOptionalPaidPotions` / `MaxOptionalPotionStrategicCost` 逐级收紧 + 低价药水优先轮询 + 无望 0 药跳 Stage 3 直奔 `W640-enh` | **`PB-085 +22.00V`（`7h/1p -25.00 Beat`）**、`PB-083` 再进至 **`11h/0p -3.85 Beat`**、`PB-091` 0 药 **`-51.00 (+24V)`** |
| 11 | `4187a3ae` | 修窄 Stage 3b `DesperateRescue`（`384 → 160`）+ 零胜率 Rollout 隔离无 Rollout 救援 | **`M1X-34 L→W`**、**`M1X-46 L→W`**（`1.x` 达 `41/49`） |
| 12 | `54e52992` | Stage 4 正交 `HotTurn1TabuFilter` 开局重探 + `ExtraTurn-T1..T3` 链式后缀 | **`PB-120 +1.00V`（Holdout `Tied`）**、`PB-009 +2.00V`（命中人类 `2h/1p T5`） |
| 13 | `6c09ad7e` | `Offense` 放开 `Reattach` 反集火罚分 + `Tabu-T2-Offense → Tabu-T3` 链式后缀 | **`PB-051 +9.00V`（Holdout `18h/0p -12.00 Tied`，Holdout 100%！）** |
| 14 | `3c6bc22b` | Stage 4 Tabu-T1 门控至 `>= 4` 回合战斗防短局挤占 W960 | `dev-01-silent-elite CoordinatorStage4 w960=True` Gate B2 全绿 |
| 15 | `a07ff109` | 高战损 Boss 匹配模式早中期 `T2..T6` 无 Rollout 后缀精修 | **`PB-021 +11.00V`**（`-42 → -31`）、**`PB-097 +1.00V`**（`-59 → -58`） |

**变更规模（`git diff --stat a98009c3..a07ff109`）**：`20 files changed, 6023 insertions(+), 809 deletions(-)`，纯 C#，核心增长位于 `src/HotSearch/HotSearchCoordinator.cs`（`+2282/-`）、`HotRolloutEvaluator.cs`、`HotParallelExpander.cs`、`HotEvaluator.cs`、`HotBeamRetention.cs`、`HotSuffixLns.cs`、`HotCombatEngine.cs`。

---

## 4. 剩余战场精确作战图（交接给下一阶段）

### 4.1 `0.x` 同起点 98 场：仅剩 4 场落后（`94/98 = 95.92%`，原 10 场已攻克 7 场）
- **已攻克 7 场**：`PB-083`（`L → W 11h/0p -3.85 Beat`）、`PB-085`（`-47 → -25 Beat`）、`PB-052`（`-67 → -56 Beat`）、`PB-051`（Holdout `-21 → -12 Tied`）、`PB-104`（`-9 → -1.40 Tied`）、`PB-071`（`-1.80 → -0.40 Beat`）、`PB-120`（Holdout `-35 → -34 Tied`）。
- **剩余 4 场落后局与精确瓶颈**：

| Case ID | 现状 (`a07ff109`) | 人类 `cV` | 差距 | 精确根因与下一步切入点 |
|---|---|---:|---:|---|
| **`PB-072`** *(dev, 本轮唯一回滑)* | `W 0h/2p T9 -1.00` | `-0.50` (`0h/1p`) | **`-0.50`** | `1.0.7` 原为 `Tied (-0.50)`；根因为 Stage 2 `ChoiceScreeningTier=2`（`pile=14/hand=20`）改变 Necrobinder 选牌轨迹，直接回退 Stage 2 会伤及 `PB-071`/`PB-083`/`PB-085`。已证 Stage 4 `W480 maxPaid=1` 不足以替代，可探索 `RunEnding` 0 伤多药局专属更宽束或轻量选择恢复 |
| **`PB-009`** *(dev)* | `W 2h/1p T5 -13.00` | `-11.00` (`2h/1p`) | **`-2.00`** | **已实质命中人类同款 `2h/1p T5` 路线**（`PAELS_EYE` T1 跳回合 + `POWER_POTION(BULK_UP)`）；`-2.00` 仅因 `0.51.9 report.json` 未扣 `Scrolls of Biting` 的 `-2` 永久 MaxHP 损失（当前内核如实扣分）。要净胜 `-11.00` 需找到 0 穿甲 `PaperCuts` 路线 |
| **`PB-091`** *(dev)* | `W 51h/0p T7 -51.00` | `-44.00` (`35h/1p`) | **`-7.00`** | 较 `1.0.7 (-75)` 已追 **`+24.00V`** 并省 2 药；剩余瓶颈是人类 T1–T3 裸吃 29 血蓄星等 T4 `WISH → DECISIONS(BULWARK×3)`，而 `Balanced` Bucket 0 对 T1–T3 29 血即时掉血扣分过重，建议在 Stage 4 后置 `Offense/Setup` 1 药通路上结合 Tabu-T1 探索高蓄能卖血开局 |
| **`PB-097`** *(dev)* | `W 49h/1p T16 -58.00` | `-38.00` (`29h/1p`) | **`-20.00`** | 较 `1.0.7 (-61)` 已追 `+3.00V`；核心仍是 6 回合视界墙与 `STABLE_SERUM` 桶内即时价值挤压（T2 捏死 `NIGHTMARE+1`、T4 卖 27 血复制 3× `WRAITH_FORM+1` 在 T2 即被 `bkt1` 淘汰），需更高层级的跨回合保留/复制组合价值建模 |

### 4.2 `1.x` 49 场：已翻胜 3 场（`41/49 = 83.67%`），剩 8 场全为 `player_won=False` 难局
- **已翻胜 3 场**：`M1X-32`（瀑布巨兽）、`M1X-34`（知识恶魔）、`M1X-46`（寄生蛙）。
- **剩余 8 场诊断定论**：
  - 瀑布巨兽 4 场（`M1X-16`、`M1X-35`、`M1X-38`、`M1X-45`）：45s 与专用 `SteamBreak`/无 Rollout 均已击破外壳（`eHP=0`），但起手血量过低（19/26 HP）或基础牌输出不足，破壳时 `SteamEruption` 仍超单回合防线，接近种子硬解上限；
  - `M1X-28`（11 HP Regent vs Aeonglass）：`GUARDS` + `COSMIC_CONCOCTION` + `PURITY+` + `DISCOVERY` 连续多选组合爆炸（历史胜线系从 T2 续解），30s 从 T1 起仍难穿透双多选链；
  - `M1X-33`（Test Subject）、`M1X-27`（40 HP 无加力 Lagavulin）、`M1X-29`（`ready=False` 非同起点）：30s 全路阵亡，低优先级。

---

## 5. 本轮新证伪避坑清单（切勿重踩！）

1. **全局 `RetainHand` 满手溢出罚分 + `DominatesCandidate`/`ComputeTacticalSignature` 溢出分桶**（Wave 6 P2 `v1/v2`）：重创 `Convergence`（`PB-086 W→L`、`M1X-24 -3V`）、`Stable Serum`（`PB-097 -12V`）和 `RetainHand`（`PB-075 W→L`），且对 `PB-104` 无转化。
2. **在 `HotEvaluator`/`HotRolloutEvaluator` 回合中直接计入 `BeforeTurnEnd` 遗物格挡（`CloakClasp`/`RippleBasin`/`Orichalcum`）**（Wave 6 P5B `v2`）：回合中手牌数随出牌递减，导致 Rollout 高估留防跳过格挡，直接把 `PB-097` 打成 `W→L`。
3. **全局取消敌方 `Strength > 20` 上限或开启 `AdaptablePower` 跨阶段血量/技能罚分**（Wave 6 P3B `v4/v5`）：Test Subject 转阶段会清空全部非 `Adaptable` Power（含 `Strength` 与 `Enrage`），一阶段最优解会主动打技能爆发；全局加罚致 `PB-021 -135V (DS=1)`、`PB-075 -34V`。
4. **大幅拉高 `PaleBlueDot`/`SpectrumShift`（如 `14` 或 `12+9`）**（Wave 6 P3B `v3` / P5B `v1`）：直接导致同为储君的哨兵 `PB-086 W→L` 或破坏 `PB-083`；当前仅保留消融验证安全的 `SpectrumShiftPower = 10`。
5. **在 Stage 3 收窄单选 `DrawPile` 检索（`WISH`）或在 Stage 4 收窄可选多选（`GUARDS`）**（Wave 6 P5A `v1/v2/v3`）：分别击穿 `M1X-39`（`-85V`）与 `PB-021`（`-177V`）；必须保持 Stage 3/4 `DrawPile` 单选 `2×` 探针预算与 Stage 4 可选多选全保真。
6. **在 Stage 1–3 全局放松 `RunEnding` 掉血权重**（Wave 6 P3B `v1/v2`）：导致 `PB-086 W→L`（30%）或 `M1X-39 -77.9V`（65%）；仅允许在 Stage 4 隔离后置通道（`relaxRunEndingOngoingHp: true`）放宽。

---

## 6. Windows 端建议后续动作（按需执行）

1. **Windows 原生全套实机与静态补验**（Mac 缺 `pwsh` 与 Godot 实机环境，Windows 可一次补齐）：
   - `pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1`
   - `OfflineSearchHarness.exe --soak-deploy --fights 200 --pool high-risk`（确认无新增部署重算）
   - `pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 ... -CleanupInstanceOnExit`（完整 Godot / UI / Mod 生命周期实机检验）
   - 异构 Diff-First 终审：用 `codex::gpt-6.2-sol` 审阅 `a98009c3..a07ff109`（重点核查 `HotParallelExpander`/`HotRolloutEvaluator` 两层缓存指纹与 `HotTranspositionTable` 跨压缩重定位安全性）。
2. **推荐的架构减法重构（可选，发 `1.0.8` 前评估）**：
   - `src/HotSearch/HotSearchCoordinator.cs` 本轮净增约 2,100 行，Stage 4 包含若干按搜索运行态指标触发的条件子通道与经验阈值（`paidV - zeroPotV >= 35.00V`、`totalChoices >= 3_500_000L`、`StrategicHpDeficit >= 15`、`>= 4` 回合 Tabu 门控、`tabu-T1 48_000` 节点上限、`SpectrumShiftPower = 10`）。
   - 虽然全部指标均为通用运行态信号且在 41 场 Holdout 取得 `0` 退步（`8 优 33 平`），但长期维护建议将 Stage 4 的多种 `SuffixPhase*` 与隔离救援通道抽象成声明式优先级调度表，顺带做一次阈值消融精简。
3. **如直接准备发 `1.0.8`**：按 `.agents/skills/release-gate/SKILL.md` 执行版本号升级、中英双语 Release Notes、最小 4 文件出包与实机 Smoke，全程遵循用户明确确认后再推送与发布。

# 测试历史卷 38

## 1.0.5 偷窃遭遇保牌保钱修复与 C# `HotKernel` 语义对拍验证

基线：基于 `1.0.5` 源码（`rust/` 零改动，沿用预构建 `sts2_combat_rs.dll`）与 Windows Release 构建（.NET 9 / STS2 `v0.114.0` / RitsuLib `0.6.16`）。

### 本轮 Windows 实测门禁（全部 PASS）

- **正式发布构建与安全门禁**：
  - `pwsh -NoProfile -File tools\build\build-local-stack.ps1 -ForPublication -SkipCopyMod`：C# **0 警告 0 错误**，通过 `Assert-ReleaseConnectionMetadata` 与 `Assert-ReleaseSecurityInvariants`，落位未改动预构建 `rust-kernel/sts2_combat_rs.dll`（`6,365,696 B`）。
  - `dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -p:CopyModOnBuild=false`：**0 警告 0 错误**。
- **离线内核与策略门禁（`OfflineSearchHarness`）**：
  - `--check-hot-layout`：**PASS**（7/7 项，57 ms，`FixedCore=1128 B`，`Total=17256 B`，2808/2808 字节翻转变异 100% 检出）。
  - `--audit-hot-coverage`：**PASS**（0 gaps，185/185 反射检查，3001 ms）。
  - `--verify-strategy-policies`：**5/5 suites, 31/31 checks PASS**（含新增 Suite E `E0`–`E5` 偷窃遭遇端到端合同：E0 `ThievingHopper-PreserveResources-Kills`、E1 `ThievingHopper-PreserveResources-LethalSurvives`、E2 `ThievingHopper-LetEscape-MinimizesHpLoss`、E3 `GremlinMerc-FatGremlin-PreserveResources-Kills`、E4 `MidCombatTurn2-ImportsStolenAndKills`、E5 `ThievingHopper-PreserveResources-SpendsPaidPotion`）。
  - `--verify-hot-parity --dop 8`：**PASS（0 failures）**：
    - Gate A：19/19 PASS；
    - Gate B1：全 6 角色（含愚者）246 步 Pack/Unpack + 重放零差异；
    - Gate B2：`DOP=1 == DOP=8` 在 `dev-00` 与 `dev-01`（Evaluate / Coordinator）逐字段一致；
    - Gate C：50,000 次 `Unpack+PlayCard+Pack+Hash` 用时 `40.53 ms`（`0.81 us/step`，`1,233,764 trans/s`，`0.0 B/step`）。
- **静态边界、独立单元与文档门禁**：
  - `pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1`：**PASS**（`hot_kernel_files=42 hot_search_files=11 search_dto_files=17`）。
  - `python -B tools\testing\run-independent-checks.py`：**6/6 PASS**。
  - `python -B tools\inspection\verify-documentation.py`：**PASS（0 errors）**。

### 未验证范围

- 发版期间 `SlayTheSpire2.exe` 正在直播运行，严格遵守不强杀游戏进程且不写入 `D:\Steam\...` 规则，本轮未向本地游戏目录部署，也未在可见 Steam 会话中执行实机运行；按指令严格跳过 Steam 创意工坊发布。

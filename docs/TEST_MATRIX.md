# CombatSolver 测试入口

## 当前版本门禁（1.1.1）

- **1.1.1**（`v0.115.0` Beta 热修：修复 `SculptingStrike+` 多选物化拆分为两次单选与 `SCULPTING_STRIKE` 无序选牌来源漏项，补齐 `N3`–`N5` 回归）：修复提交 `ecc6911c` 已通过 Release 主工程与 `OfflineSearchHarness` 编译（0 错 0 警）、`OfflineSearchHarness --check-hot-layout`（20/20 PASS，含 `N1`–`N5`）、`--verify-strategy-policies`（33/33 PASS）、`--verify-hot-import`（5/5 PASS）、`verify-refactor-boundaries.ps1`、`run-independent-checks.py`（11/11 PASS）与 `verify-documentation.py`（`DOCUMENTATION_OK`）；本次定向热修跳过 Vast.ai 回归与夸克上传，随后于发布阶段执行 `-ForPublication` 构建、连接与安全元数据校验及 `1.0.9` PE 元数据差分；玩家更新说明见 [1.1.1 更新日志](releases/1.1.1-RELEASE_NOTES.md)。
- **1.1.0**（`feat/v0.115.0` 待发版准备：适配《杀戮尖塔 2》`v0.115.0` Beta 与多模式角色战绩统计，同步愚者／亡灵契约师卡牌重做与敌人／战斗结算规则，并彻底移除旧版 Rust 内核与残留组件）：已通过 Release 编译（`CopyModOnBuild=false`，C# 0 错 0 警，`FileVersion=1.1.0.0`）、`run-independent-checks.py`（11/11 PASS）与 `verify-documentation.py`（`DOCUMENTATION_OK`）；正式发布前仍需视发版流程补跑发布连接元数据校验、最小 ZIP 组装及按需刷新本地 Steam 目录；玩家更新说明见 [1.1.0 更新日志](releases/1.1.0-RELEASE_NOTES.md)。
- **1.0.9**（无损上界剪枝与双轨智能早停、佩尔之泪／冰淇淋跨回合留费与 X 费评估、诅咒／状态／开局抉择优化、「更好世界线」提醒与战后常驻金色浮条、选牌遮挡超时修复、纯 C# 求解内核统一及多项语义与录制修复）：Release 发布构建（C# 0 错 0 警、`Assert-ReleaseConnectionMetadata` 通过）、`OfflineSearchHarness` 编译（0 错 0 警）、`OfflineSearchHarness --check-hot-layout`（19/19 PASS）、`verify-refactor-boundaries.ps1`（`REFACTOR_BOUNDARIES_OK`）、`verify-tools.py`（`TOOLS_OK`）、`verify-documentation.py`（`DOCUMENTATION_OK`）与 `run-independent-checks.py`（11/11 PASS）全部通过；玩家更新说明见 [1.0.9 更新日志](releases/1.0.9-RELEASE_NOTES.md)。
- **1.0.8**（实时预览与状态栏升级、搜索深度与混沌药水规划、多项语义与选牌修复）：Release 主工程与 `OfflineSearchHarness` 编译（0 错 0 警）、发布连接元数据校验（`Assert-ReleaseConnectionMetadata`）、`verify-refactor-boundaries.ps1`（`REFACTOR_BOUNDARIES_OK`）、`verify-documentation.py`（`DOCUMENTATION_OK`）、`run-independent-checks.py`（10/10 PASS）与 `OfflineSearchHarness --check-hot-layout`（11/11 PASS）全部通过；玩家更新说明见 [1.0.8 更新日志](releases/1.0.8-RELEASE_NOTES.md)。
- **1.0.7 集群黄金集基线**：Vast.ai 219 场全量黄金集（`Medium / 15s / DOP=4`）总胜场 `207/219 (94.5%)`（0 硬错 / 0 非计划重算 / 0 选牌错配 / 0 胜转败；`0.x` 同起点 98 场 `97/98`、`89.8%` 优或平；Holdout 同起点 31 场 `31/31`、`93.5%` 优或平；`1.x` `38/49`）、`--verify-strategy-policies`（31/31）、`--verify-hot-parity --dop 8`（Gate A 19/19、Gate B1 246 步/6 角色、Gate B2 DOP1==DOP8 + 严格前缀单调、Gate C `0.0 B/step`, `1,610,596 trans/s`），完整记录见 [1.0.7 交接手册](archive/performance/handoff-mac-1.0.7.md)。

## 离线与集群验证入口

- **本机秒级轻检（游玩期 `-m:2` / `--dop 2`）**：`OfflineSearchHarness.exe --check-hot-layout`、`--verify-hot-import`、`python -B tools\testing\run-independent-checks.py`、`pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1`、`python -B tools\inspection\verify-tools.py`、`python -B tools\inspection\verify-documentation.py`。
- **Vast.ai 192 核分片门禁（严禁 `1w`）**：`python tools/search/vast_runner.py touchstone --workers 16 --dop 4`、`full219 --workers 24 --dop 4`、`gates-dop8`、`soak --workers 32 --dop 4`、`fuzz --workers 16 --dop 4`、`batch-bundles --workers 16 --dop 4`（完整说明见 [OFFLINE_SEARCH_HARNESS.md](OFFLINE_SEARCH_HARNESS.md)）。

## 当前矩阵命令

矩阵启动器只读取本节的平台原生命令；历史记录不作为自动执行清单。以下两项分别检查稳定根捕获 + `HotRootBundle` Pack/Unpack 往返合同，以及原版铁甲战士整场自动部署。需要当前游戏及 RitsuLib 路径，矩阵启动器统一管理实例并在结束时清理；**本机正在运行可见 `SlayTheSpire2.exe` 时严禁执行无头矩阵**。

```powershell
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId COMBAT-ROOT-SNAPSHOT-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -StopAfterCombatRootSnapshotAssertion -HeadlessFastModeForTest Instant -TimeoutSeconds 120
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId IRONCLAD-AUTO-DEPLOY-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -HeadlessFastModeForTest Instant -DeploymentFastModeForTest Instant -DeploymentInterActionDelaySecondsForTest 0 -TimeoutSeconds 120
```

```bash
./tools/testing/run-unattended-test.sh --scenario-id COMBAT-ROOT-SNAPSHOT-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --stop-after-combat-root-snapshot-assertion --headless-fast-mode-for-test Instant --timeout-seconds 120
./tools/testing/run-unattended-test.sh --scenario-id IRONCLAD-AUTO-DEPLOY-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --headless-fast-mode-for-test Instant --deployment-fast-mode-for-test Instant --deployment-inter-action-delay-seconds-for-test 0 --timeout-seconds 120
```

## 历史验证归档

`0.14.0`–`1.1.0` 全部分卷验证记录（含 PR #203 / #204 / #207 / #224、社区批次 B013 / Q010 / Q013 / Q015 与专项报告）已完整归档至 [测试入口历史索引](archive/testing/README.md)。

<a id="0491-日志站硬逻辑2026-10-04"></a><a id="开局药水补搜准入"></a><a id="手牌上限状态一致性pr-224"></a><a id="v01130-标准模式适配"></a><a id="0113-实例状态与-rng-问题包"></a><a id="0113-part-2恐惧与极速"></a><a id="0512-属性削减与诅咒持续时间"></a>

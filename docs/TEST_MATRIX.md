# CombatSolver 测试入口

## 1.0.8 实时预览与状态栏升级、搜索深度与混沌药水规划及多项修复

Release 主工程与 `OfflineSearchHarness` 编译（0 错 0 警）、发布连接元数据与安全不变量校验（`Assert-ReleaseConnectionMetadata`）、`verify-refactor-boundaries.ps1`（`REFACTOR_BOUNDARIES_OK`）、`verify-documentation.py`（`DOCUMENTATION_OK`）、`run-independent-checks.py`（10/10 PASS）与 `OfflineSearchHarness --check-hot-layout`（11/11 PASS）全部通过；发布说明见[1.0.8 更新日志](releases/1.0.8-RELEASE_NOTES.md)。

## 1.0.7 Wave 3B/4A/4D/5 搜索内核升级、金色更优世界线横幅与热键隔离

Vast.ai 219 场全量黄金集（`Medium / 15s / DOP=4`）总胜场 `207/219 (94.5%)`（0 硬错 / 0 非计划重算 / 0 选牌错配 / 0 胜转败；`0.x` 同起点 98 场 `97/98`、`89.8%` 优或平；Holdout 同起点 31 场 `31/31`、`93.5%` 优或平；`1.x` `38/49`）、`--verify-strategy-policies`（31/31）、`--verify-hot-parity --dop 8`（Gate A 19/19、Gate B1 246 步/6 角色、Gate B2 DOP1==DOP8 + 严格前缀单调、Gate C `0.0 B/step`, `1,610,596 trans/s`）、`--check-hot-layout`（9/9）、架构边界与 7/7 独立检查完整记录见[1.0.7 交接手册](archive/performance/handoff-mac-1.0.7.md)。

## 1.0.6 Var0 精度导入、Wither 扣血与 12 张动态计算牌差值去重

`--verify-hot-import`（5/5 实机 `sts2.dll` 导入回归）、`--verify-strategy-policies`（5/5 suites、31/31 checks）、`--verify-hot-parity --dop 8`（Gate A 19/19、Gate B1 6 角色 246 步、Gate B2 DOP1==DOP8、Gate C `1,269,741 trans/s`, `0.0 B/step`）、`--check-hot-layout`（7/7）、`--audit-hot-coverage`（0 gaps, 185/185）、发布安全门禁、工具/覆盖率/文档与 6/6 独立检查全绿记录见[历史卷 39](archive/testing/volume-39.md)。

## 1.0.5 偷窃遭遇保牌保钱修复与 C# `HotKernel` 语义对拍

`--verify-strategy-policies`（5/5 suites、31/31 checks，含 Suite E `E0`–`E5` 偷窃遭遇端到端合同）、`--verify-hot-parity --dop 8`（Gate A 19/19、Gate B1 6 角色 246 步、Gate B2 DOP1==DOP8、Gate C `1,233,764 trans/s`, `0.0 B/step`）、`--check-hot-layout`、`--audit-hot-coverage`（0 gaps, 185/185）、发布安全门禁与 6/6 独立检查全绿记录见[历史卷 38](archive/testing/volume-38.md)。

## 1.0.4 原生 Rust 并行战斗内核集成与审计加固

Rust 工作区 Release 测试（`sts2-kernel` 14/14、`sts2-ffi` 10/10、`sts2-search` 29+35 全通过）、带 `sts2_combat_rs.dll` 的发布安全门禁、无 Cargo 托管回退构建、6/6 独立检查与 `--verify-hot-parity` / `--verify-strategy-policies`（25/25）全绿记录见[历史卷 37](archive/testing/volume-37.md)。

```text
./tools/testing/run-unattended-test.sh --verify-in-combat-rust-kernel-contract --cleanup-instance-on-exit
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -VerifyInCombatRustKernelContract -CleanupInstanceOnExit
```

## 1.0.3 STS2 v0.114.0 适配与安全加固

v0.114.0 全实体零缺口审计、800 场零差异差分模糊、200 场零重算实机部署压测、发布二进制安全扫描与全量门禁见[历史卷 36](archive/testing/volume-36.md)。

## 1.0.2 搜索策略调优与高风险战斗重算清零

2,600 场全绿差分模糊（4 种子零差异零崩溃）、400 场零重算实机部署模拟、170 局搜索质量与耗时对照及 4 项快速内核/策略门禁见[历史卷 35](archive/testing/volume-35.md)。

## 1.0.1 策略通路恢复与高风险重算清零

全部 25 项策略端到端合同、双 500 场差分模糊（`seed=4026` high-risk 与 `seed=3026` all）、`seed=4026` 高风险 300 场部署零重算与 `seed=9001` 120 场零重算验证见[历史卷 34](archive/testing/volume-34.md)。

## 1.0.0 新一代高速引擎与 0.113.1 适配

架构/工具门禁、离线内核自洽与确定性、120 场零计划外重算部署压测、300 场差分模糊、离线提速对照及无头首战卡顿验证见[历史卷 33](archive/testing/volume-33.md)。

## 0.51.9 愚者能力牌路线优化

能力牌登记、万事无忧的触发合同及愚者整场对照见[历史卷 32](archive/testing/volume-32.md)。

## 0.51.8 治疗补丁启动修复

治疗后置补丁加载时的求解、治疗原生差分和日志包回执合同见[历史卷 31](archive/testing/volume-31.md)。

## 0.51.7 薄荷尖塔兼容与诊断取证

真实薄荷尖塔与 BaseLib 的原生差分、诊断 ZIP 和上传回执合同见[历史卷 30](archive/testing/volume-30.md)。

## 0.51.6 社区 PR 与工具整合

原生差分、离线合同、独立检查和测试工具的复跑入口见[历史卷 29](archive/testing/volume-29.md)。

## 0.51.5 结算顺序与运行时交接

定向原生差分、第二回合续用、便携 GC 合同及未验证项见[历史卷 28](archive/testing/volume-28.md#0515-结算顺序与运行时交接)。

## 0.51.4 战斗逻辑与选牌续接

5 项定向原生验证、复跑入口和未验证项见[历史卷 27](archive/testing/volume-27.md#0514-战斗逻辑与选牌续接)。

## 0.51.3 同牌多减益与部署异常

本轮三项定向原生差分、复跑入口及待定位的原生飞刀异常见[历史卷 26](archive/testing/volume-26.md#0513-同牌多减益与部署异常)。

## 0.51.2 属性削减与诅咒持续时间

0.51.2 的族母、诅咒持续时间、仪式兽最小差分及验证范围见[历史卷 25](archive/testing/volume-25.md#0512-属性削减与诅咒持续时间)。

## 0.113 实例状态与 RNG 问题包

0.51.1 的最小差分、失败记录与验证范围见[历史卷 24](archive/testing/volume-24.md#0113-实例状态与-rng-问题包)。

## 0.113 Part 2：恐惧与极速

0.51.1 的领域、怪物、随机生成、六角色集成、续用与恢复证据见[历史卷 24](archive/testing/volume-24.md#0113-part-2恐惧与极速)。

## 请求预算显示

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#请求预算显示)。

## v0.113.0 标准模式适配

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#v01130-标准模式适配)。

## 首领卖血预算搜索

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#首领卖血预算搜索)。

## 社区批次 Q010 与组合补搜

现行组合入口按共享节点与时间准入，执行期间在每批提交边界处理内存预约、回收和停止。原包 SearchOnly、Beam 组合检查及真实 CLR 合同的结果、失败与未验证项见 [历史卷 20](archive/testing/volume-20.md#社区批次-q010-与组合补搜)。

## 0.50.1 智能药水机会成本

终局单药／双药低收益拒绝与 Force、奖励抵扣、原价高收益哨兵历史结果见[问题记录](issues/potion-opportunity-20261006.md)（原生 runId `d9629992ac31423586c7465510c18f6d` Passed，旧独立检查脚本已随旧栈退出当前树）。

## 社区批次 Q015：路线保留

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#社区批次-q015路线保留)。

## 社区批次 Q013 同根哨兵与部署夹具

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#社区批次-q013-同根哨兵与部署夹具)。

## 开局药水补搜准入

固定两槽满栏，使用原版奖励 RNG 捕获确定掉药／不掉药的搜索根。`SMART-OPENING-POTION-ADMISSION` 覆盖低损共同准入与换药抵扣，`SMART-OPENING-POTION-VALUE` 覆盖原价省血边界。失败基线、最终结果与验证范围见 [历史卷 20](archive/testing/volume-20.md#开局药水补搜准入)。

```text
pwsh -NoProfile -File tools/testing/run-unattended-test.ps1 -ScenarioId SMART-OPENING-POTION-ADMISSION -CharacterId SILENT -EncounterId FUZZY_WURM_CRAWLER_WEAK -EnemyCurrentHp 1000 -EnableNoGcRegionForTest 0 -TimeoutSeconds 120 -CleanupInstanceOnExit
./tools/testing/run-unattended-test.sh --scenario-id SMART-OPENING-POTION-ADMISSION --character-id SILENT --encounter-id FUZZY_WURM_CRAWLER_WEAK --enemy-current-hp 1000 --enable-no-gc-region-for-test 0 --timeout-seconds 120 --cleanup-instance-on-exit
```

将 ScenarioId 改为 `SMART-OPENING-POTION-VALUE` 可单独执行原价省血边界。

## 0.49.1 日志站硬逻辑（2026-10-04）

强制结束回合选牌、群体 Power、死亡金币回调、延迟能量／等离子球、开局小刀、回合末自动出牌、行动意图、资源隔离、反应格挡和界面归属的原生差分见 [逐类验收](issues/0.49.1-hardbugs-20261004.md#原生验收证据)。该记录保留失败基线、runId、复跑入口、第三方边界及未验证项；生产部署合同包含增量验证和计划外重算断言。

0.49.2 内容性 Mod 失败分类的原生合同、完整命令及未验证范围见[历史卷19](archive/testing/volume-19.md)。

## 0.49.1 内存提交回归（2026-10-04，历史）

旧 NoGC / 默认 GC 回收检查记录、固定报告身份与触发窗口保留在[排查记录](issues/0.49.0-memory-commit-regression-20261004.md)；对应 `SearchGcPolicy` 与独立检查已随 HotKernel v2 退役。

## PR #203 的机制合同

金币、最大生命回复与遗物间接回复的贡献者证据见 [专题记录](performance/gold-max-hp-healing-20261003.md)。独立场景为 `GOLD-HEALING-MECHANISMS`、`MAX-HP-HEALING-CALLBACKS`、`FEED-MAX-HP-CAP`、`RELIC-MAX-HP-HEALING-BOUNDS` 和 `AXEBOT-JOSS-DEFERRED-FORK`，均从平台原生无人入口运行，使用 IRONCLAD、FUZZY_WURM_CRAWLER_WEAK、120 秒上限及实例清理。原作者结果与本轮合并验证分别记账。

金币和回复合同同时传 `-EvidenceDirectory .local/validation/pr203/<场景>`（Bash：`--evidence-directory`），初始生命为 50/80。金纸合同还传 `-RelicsPath coverage/fixtures/regressions/axebot/axebot-joss-deferred-relics.json`（Bash：`--relics-path`）。搜索阶段顺序合同为 `KNOWN-HEALING-MEMBERS` 和 `KNOWN-HEALING-OPENING`，使用 SILENT；受影响的固定前缀合同使用 IRONCLAD，强制结束回合牌合同使用 REGENT。

## 当前矩阵命令

矩阵启动器只读取本节的平台原生命令；历史记录不作为自动执行清单。以下两项分别检查稳定根捕获 + `HotRootBundle` Pack/Unpack 往返合同，以及原版铁甲战士整场自动部署。需要当前游戏及 RitsuLib 路径，矩阵启动器统一管理实例并在结束时清理。

```powershell
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId COMBAT-ROOT-SNAPSHOT-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -StopAfterCombatRootSnapshotAssertion -HeadlessFastModeForTest Instant -TimeoutSeconds 120
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId IRONCLAD-AUTO-DEPLOY-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -HeadlessFastModeForTest Instant -DeploymentFastModeForTest Instant -DeploymentInterActionDelaySecondsForTest 0 -TimeoutSeconds 120
```

```bash
./tools/testing/run-unattended-test.sh --scenario-id COMBAT-ROOT-SNAPSHOT-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --stop-after-combat-root-snapshot-assertion --headless-fast-mode-for-test Instant --timeout-seconds 120
./tools/testing/run-unattended-test.sh --scenario-id IRONCLAD-AUTO-DEPLOY-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --headless-fast-mode-for-test Instant --deployment-fast-mode-for-test Instant --deployment-inter-action-delay-seconds-for-test 0 --timeout-seconds 120
```


## 0.48.0 硬错误机制合同

历史结果和复跑命令见[历史卷 22](archive/testing/volume-22.md)。

## 社区批次 B013 回归夹具（2026-10-03，Refs #172）

PR #204 五项夹具原记录、变基复跑与哨兵明细见[历史归档](archive/testing/pr203-204-b013-20261004.md#社区批次-b013-回归夹具2026-10-03refs-172)。

## PR #203、#204 合并验收（2026-10-04）

13 项无头验收 runId、真实 CLR 工具与 L0 门禁完整明细见[历史归档](archive/testing/pr203-204-b013-20261004.md#pr-203204-合并验收2026-10-04)。


## 性能研究分支

既有组件、药水、魂枢及未达标原型的合同与历史结果见[历史卷18](archive/testing/volume-18.md)。PR #207最新上游整合、逐次ABBA、23根品质回归及NoGC波动/超时限制见[当前验收](performance/pr207-upstream-0494-integration-20261005.md)。

## 手牌上限状态一致性（PR #224）

原版根／Fork 合同与贡献者的动态上限及耗时证据见[历史卷21](archive/testing/volume-21.md#手牌上限状态一致性pr-224)。

# 问题包与提交协议 v2

0.33.8 开始，玩家描述、联系信息和自动元数据分开提交。新旧问题包统一由 `OfflineSearchHarness --replay-bundle`（纯 .NET 离线宿主，见 [OFFLINE_SEARCH_HARNESS.md](OFFLINE_SEARCH_HARNESS.md)）读取与锁步复现；客户端向后台 `/api/v2/reports` 上传（旧 `/api/v1/reports` 保留），Agent 端批量筛选与分诊走 `/api/agent/v1`。

## 包目录

```text
triage-summary.json                 [v2 增强] 单文件顶层预筛摘要（schemaVersion=1，camelCase，<8 KiB）
report.json                         报告身份、版本、玩家描述、战斗元数据、自动分类、战损比较、可选 triage 预筛块
README.txt
diagnostics/                        环境、设置、当前状态、路线、重算审计、日志
diagnostics/environment.json        运行环境与洁净 Mod 分类（v3 起过滤 DMDASM.* 与系统 DLL，单列 suspiciousEnvFlags）
diagnostics/replan-audit.txt        重算审计与 deploys/solver_actions/player_actions/system_actions/engine 计数
diagnostics/combat-state.json       根状态、exactContinuationState 与拒绝原因
diagnostics/logs/index.json         独立日志范围、记录数量和写盘错误/不完整原因
diagnostics/logs/history.json       本次跑局此前战斗摘要（最多 100 场）
diagnostics/logs/combat/*.jsonl     当前/最近一场战斗详细日志（如 000.jsonl）
diagnostics/logs/process/*.jsonl    战斗外的进程日志
replay/manifest.json
replay/checkpoint.json              v2 检查点索引，含恢复材料路径、build.mods 与 recording.inputOrigins
replay/current/recording/origin.json  当前战斗种子与 modelIdHash（战后导出为 replay/recent/...）
replay/current/recording/events.jsonl 原生输入事件流（Sequence/Origin/Payload）
```

- **`triage-summary.json`（向后兼容新增）**：位于 ZIP 根目录，采用 `camelCase`，聚合 `combat`、`environment`（`platformOs`、`isMobile`、`modelIdHash`、`expectedVanillaModelIdHash`、`modelHashMatchesVanilla`、`vanillaContentGatePassed`、`installedMods`、`nonSystemThirdPartyAssemblies`、`suspiciousAssemblies`、`suspiciousEnvFlags`、`nonSystemModCount`、`filteredSystemAssemblyCount`、`filteredDynamicPatchAssemblyCount`）、`execution`（`engineBackend`、`solverDeployCount`、`eventOriginCounts`、`hasSolverDeploy`、`isPureManual`、`recordingComplete`）与 `signals`（`unexpectedReplans`、`replanCounts`、`issueKinds`、`worldlineVerdict`、`firstError`、`playerHasNote`），单文件 1 次读取即可完成原版/第三方/纯手操分流，不破坏既有 `schemaVersion=2` 校验。
- **`diagnostics/environment.json` v3**：在原有 OS/架构基础上增补 `platformOs`、`isMobile`、`installedMods`、`nonSystemThirdPartyAssemblies`、`suspiciousAssemblies`、`suspiciousEnvFlags`、`filteredDynamicPatchAssemblyCount`、`filteredSystemAssemblyCount`，默认折叠 `DMDASM.*.Cecil` 动态补丁与系统白名单程序集，避免上千条噪音淹没真实第三方 Mod 或内存注入修改器（如 `TrDotNetIPC_*`、`WeMod*`、`STS2Mobile`）。

报告编号在导出时生成。文件名含 Mod 版本、遭遇 ID 和报告编号。原生事件、RNG、检查点选择及最多 6 个检查点的保留逻辑沿用原协议。

遇到预测语义未支持或玩法 Mod 不兼容时，`diagnostics/combat-state.json` 的 `exactContinuationState` 为 `null`，`exactContinuationStateRejection` 记录拒绝原因。问题包继续收集常规战斗诊断、日志和已有回放材料。检查点恢复仍以 `replay/checkpoint.json` 的材料为准。

0.34.0 起，CombatSolver 使用独立异步日志，问题包不附带 `godot.log`。默认进入下一场战斗时，上一场的详细日志退化为摘要，磁盘明细异步清理；战后尚未进入下一场时仍可提交完整最近战斗。问题反馈设置里的“保留本进程全部战斗日志”打开后，进入下一场时保留上一场的详细 JSONL 文件，便于分析同一游戏进程中的多场战斗；已清理的文件无法恢复。此选项只保留本地文件，问题包仍只附当前/最近战斗的详细日志与最多 100 场摘要。提交调用冻结消息前缀，上传失败保留的 ZIP 不随之后战斗改变。

日志位于游戏用户目录 `logs/CombatSolver/<进程实例>/`。生产线程只入队，后台序列化与写盘；待写内存上限 8 MiB、当前战斗文件 32 MiB、战斗外文件 4 MiB。达到限制或发生 I/O 错误时，`diagnostics/logs/index.json` 的 `error` 明确标记记录不完整，不阻塞游戏等待写盘。导出按约 256 KiB、完整 JSON 行边界切片，单条长记录可超过片长。

`diagnostics/logs/combat/*.jsonl` 每行包含时间戳（UTC 毫秒）、日志级别与消息正文：历史旧包采用 PascalCase（`Time`、`Level`、`Message`），新版统一输出 camelCase（`time`、`level`、`message`）；`replay/*/recording/events.jsonl` 保持 PascalCase（`Sequence`、`Origin`、`Payload`）以兼容历史语料——所有日志与回放读取端须统一大小写不敏感解析。`ROUTE_REPLAY` 给出 `traceId` 和比较范围，`ROUTE_ACTION` 按 `index` 保存动作、目标/选择与双方已有标量，`ROUTE_HEALTH` 保存该次回放的伤害/治疗来源；`FAILED_CANDIDATE` 保存失败展开的前缀及尝试动作。首个标量差异不等于首个完整语义差异；完整状态对账仍看最终失败的 `expectedFinalState`/`actualFinalState`。原生输入的完整度仍由 `replay/checkpoint.json` 的 `recording` 字段说明。

必需的部署状态、续用差异、最终路线和错误证据默认记录；设置里的“搜索分支调试日志”只控制额外候选细节，默认关闭，避免增加搜索开销或强制单线程。

## 元数据

- `schemaVersion=2`、`reportId`（32 位小写 GUID）、`createdAt`（UTC）、`modVersion`（三段版本）、`gameVersion`（游戏发布版本；无法获取为 `null`）。
- `playerDescription` 只包含玩家文字，最多 4000 字符。联系方式只在表单 `contact` 中传输，最多 64 字符；不写入问题包设置或 `report.json`。
- `combat`：`sessionId`、`encounterId`/`encounterName`/`encounterType`、`characterId`/`characterName`、`gameMode`、`engineBackend`（当前仅产出 `csharp`；`rust` / `rust_fallback` 仅见于 1.0.4–1.0.8 历史问题包）、`monsters`（去重的 `id`/`name`）、`ascension`、`act`（从 1 开始）、`floor`、`controlMode`。主线程随取证冻结，怪物集合保留这场战斗已观察到的种类；战后导出使用这场战斗的缓存。没有战斗为 `null`。
- `triage`（顶层可选预筛标量块，<1 KiB，向后兼容 `schemaVersion=2`）：包含 `modelIdHash`、`modelHashMatchesVanilla`、`vanillaContentGatePassed`、`nonSystemModCount`、`thirdPartyMods`、`suspiciousEnvFlags`、`platformOs`、`isMobile`、`solverDeployCount`、`solverActionCount`、`playerActionCount`、`recordingComplete`，供服务端与 Agent 在不下载 ZIP 的前提下直接分流。
- `classification`：状态不一致、执行漂移、续接缺失、计划耗尽、手操偏离的重算次数，以及带 `kind`/`count`/`detail` 的异常列表。计划外重算 = 状态不一致 + 执行漂移。纯 `continuation_missing` 且 `unexpectedReplans == 0 && issues == []` 不触发自动异常上传横幅。
- 失败入口确认模型来自尚未适配的内容 Mod 时，分类只记 `IncompatibleGameplayMod`，`detail` 保存 Mod 名称及 ID；弹窗显示暂未适配并停止求解，这个类别不触发上传提醒。其他异常保留真实主类别与派生诊断；本场实际存在第三方内容、修改器或移动端非原版环境时统一省去自动上传引导并在手动反馈弹窗顶部温和提示。原版内容场景的未支持效果、运行库与平台错误继续保留上传提醒。
- 搜索期间记录到 `player` 来源的输入，结果过期记为 `ManualSearchResultStale`，提示重新计算。该类别不触发上传引导。来源不明的过期仍记 `SearchResultStale`；整场 `controlMode` 不用于推断某一次过期的原因。
- 顶层 `schemaVersion` 保持 2。`worldlineComparison.comparisonVersion=2` 使用 `trigger=ManualResearch` 表示实机前缀接重算后缀，`trigger=ActualVictory` 表示经 `CombatWon` 确认的实战胜利。两端使用 `anchorCheckpointId`、`currentCheckpointId`、`anchorTurnNumber`、`currentTurnNumber`，共享六条检查点上限。`anchorEngine=csharp`，重算的 `currentEngine=csharp`，实战胜利的 `currentEngine=null`。`prefixParityVerified` 表示已验证前缀一致性，`playerDivergenceEvent` 指向首次玩家偏离的原生事件。
- `anchor` 和 `candidate` 记录 `netEconomicValueCenti`、`netPersistentHpDeltaCenti`、`netPotionOpportunityCostCenti`、`combatEndedTurn`、`survives`、`endPlayerHp`、`endPlayerMaxHp`、`postCombatMonotoneHeal` 和 `forfeitsEncounterGold` 等终局指标。`deltas.netEconomicValueCenti`、`netPersistentHpCenti` 和 `netPotionOpportunityCostCenti` 均为候选减锚点，`rawHpLossReduction` 为锚点战损减候选战损。净值增加时发送 `Improved`，保命或资源保全优先胜出且净值差小于等于零时发送 `ResourceTrade`。两类报告均保留真实差值，`hasResourceTradeoff` 和 `pureParetoDominance` 供展示和筛选。
- `ManualResearch` 同时提供旧筛选使用的 `comparisonKind=projected_comparison`、`manualProjectionComparison` 和 `hpLoss.kind=manual_projection`。预测总战损满足 `reduction=before-after`，整场预计总用药满足 `additionalPotionCount=max(0,current-previous)`、`potionHpCost=9*additionalPotionCount`、`potionAdjustedHpReduction=reduction-potionHpCost`。`ActualVictory` 的经济量由 `worldlineComparison` 提供。
- `bundle` 声明包结构版本及 `checkpointIndexPath=replay/checkpoint.json`。元数据筛选与恢复成功是不同概念，是否能恢复须由回放工具验证。

## 上传与后端

multipart 字段：`report`（ZIP）、`metadata`（与包内 `report.json` 内容一致）、`submissionId`（等于 `reportId`）、`description`（等于 `playerDescription`）、`contact`。沿用 `X-CombatSolver-Key`，ZIP 上限 128 MiB，元数据上限 256 KiB。服务端检查 ZIP 路径、重复项、展开总量和元数据一致性；不解压玩家文件到应用目录。

新提交返回 201；相同报告 ID、文件内容、元数据及联系方式重试返回 200 和同一回执；编号被不同内容占用返回 409。回执含 `id`、`submissionId`、`sizeBytes`、`receivedAt`、`storedAs`、`duplicate`。客户端只在确认编号和实收大小后显示成功，失败保留本地包。

HTTPS 地址为 `https://43.249.195.13:10289/api/v2/reports`。客户端固定证书 SHA-256，同时校验名称和有效期；不继承游戏代理、不接受重定向。

后台管理与 Agent 接口 `/api/agent/v1` 共用统一筛选契约：支持按 Mod/游戏版本、时间窗（`since`/`until`）、原版与环境预筛（`vanilla_only`、`is_mobile`、`max_third_party_mods`）、托管活动（`has_solver_deploy`）、分诊状态（`triage_status`）、战斗/怪物/角色/模式/引擎后端/异常类型/战损下降/计划外重算次数组合查询，以及 `dedup=session` 与 `compact=true` 紧凑摘要；并提供 `GET /api/agent/v1/reports/stats`、单包轻摘要 `GET /api/agent/v1/reports/{id}/triage-summary`、免 Cookie 批量下载 `POST /api/agent/v1/reports/batch-download`（上限 100 项 / 128 MiB）及带乐观锁 `revision` 的写分诊端点 `PATCH /api/agent/v1/reports/{id}/triage` 与 `POST /api/agent/v1/reports/batch-triage`。未知值与零分开；数值筛选排除未知值。

汇总 ZIP 包含 `index.json`（报告清单、元数据、文件可用性）、`反馈汇总.csv` 和 `reports/<reportId>.zip`。被清理的文件在清单中显式标为不可用，元数据仍保留。后端迁移旧数据库只新增可空列与索引，不臆测旧报告缺失字段。

# 问题包与提交协议 v2

0.33.8 开始，玩家描述、联系信息和自动元数据分开提交。旧问题包仍可由 CheckpointTool 读取；新客户端向 miaovps 的 `/api/v2/reports` 上传，旧 `/api/v1/reports` 接口保留。

## 包目录

```text
report.json                 报告身份、版本、玩家描述、战斗元数据、自动分类、战损比较
README.txt
diagnostics/                环境、设置、当前状态、路线、重算审计、日志
diagnostics/logs/index.json 独立日志范围、记录数量和不完整原因
diagnostics/logs/history.json 本次跑局此前战斗摘要（最多 100 场）
diagnostics/logs/combat/*.jsonl 当前/最近一场战斗详细日志
diagnostics/logs/process/*.jsonl 战斗外的进程日志
replay/manifest.json
replay/checkpoint.json      原 v2 检查点索引，包含所有恢复材料路径
replay/current/...          当前战斗；战后导出改为 recent，仅保留一场
```

报告编号在导出时生成。文件名含 Mod 版本、遭遇 ID 和报告编号。原生事件、RNG、检查点选择及最多 6 个检查点的保留逻辑沿用原协议。

遇到预测语义未支持或玩法 Mod 不兼容时，`diagnostics/combat-state.json` 的 `exactContinuationState` 为 `null`，`exactContinuationStateRejection` 记录拒绝原因。问题包继续收集常规战斗诊断、日志和已有回放材料。检查点恢复仍以 `replay/checkpoint.json` 的材料为准。

0.34.0 起，CombatSolver 使用独立异步日志，问题包不附带 godot.log。默认进入下一场战斗时，上一场的详细日志退化为摘要，磁盘明细异步清理；战后尚未进入下一场时仍可提交完整最近战斗。问题反馈设置里的“保留本进程全部战斗日志”打开后，进入下一场时保留上一场的详细 JSONL 文件，便于分析同一游戏进程中的多场战斗；已清理的文件无法恢复。此选项只保留本地文件，问题包仍只附当前/最近战斗的详细日志与最多 100 场摘要。提交调用冻结消息前缀，上传失败保留的 ZIP 不随之后战斗改变。

日志位于游戏用户目录 `logs/CombatSolver/<进程实例>/`。生产线程只入队，后台序列化与写盘；待写内存上限 8 MiB、当前战斗文件 32 MiB、战斗外文件 4 MiB。达到限制或发生 I/O 错误时，index.json 的 error 明确标记记录不完整，不阻塞游戏等待写盘。导出按约 256 KiB、完整 JSON 行边界切片，单条长记录可超过片长。

JSONL 每行包含 Time（UTC 毫秒）、Level、Message。ROUTE_REPLAY 给出 traceId 和比较范围，ROUTE_ACTION 按 index 保存动作、目标/选择与双方已有标量，ROUTE_HEALTH 保存该次回放的伤害/治疗来源；FAILED_CANDIDATE 保存失败展开的前缀及尝试动作。首个标量差异不等于首个完整语义差异；完整状态对账仍看最终失败的 expectedFinalState/actualFinalState。原生输入的完整度仍由 replay/checkpoint.json 的 recording 字段说明。

必需的部署状态、续用差异、最终路线和错误证据默认记录；设置里的“搜索分支调试日志”只控制额外候选细节，默认关闭，避免增加搜索开销或强制单线程。

## 元数据

- `schemaVersion=2`、`reportId`（32 位小写 GUID）、`createdAt`（UTC）、`modVersion`（三段版本）、`gameVersion`（游戏发布版本；无法获取为 null）。
- `playerDescription` 只包含玩家文字，最多 4000 字符。联系方式只在表单 `contact` 中传输，最多 64 字符；不写入问题包设置或 report.json。
- `combat`：sessionId、encounterId/encounterName/encounterType、characterId/characterName、monsters（去重的 id/name）、ascension、act（从 1 开始）、floor、controlMode。主线程随取证冻结，怪物集合保留这场战斗已观察到的种类；战后导出使用这场战斗的缓存。没有战斗为 null。
- `classification`：状态不一致、执行漂移、续接缺失、计划耗尽、手操偏离的重算次数，以及带 kind/count/detail 的异常列表。计划外重算 = 状态不一致 + 执行漂移。
- 失败入口确认模型来自尚未适配的内容 Mod 时，分类只记 `IncompatibleGameplayMod`，detail 保存 Mod 名称及 ID；弹窗显示暂未适配并停止求解，这个类别不触发上传提醒。其他异常保留真实主类别与派生诊断；本场实际存在第三方内容时统一省去上传引导。原版内容场景的未支持效果、运行库与平台错误继续保留上传提醒。
- 搜索期间记录到 player 来源的输入，结果过期记为 `ManualSearchResultStale`，提示重新计算。该类别不触发上传引导。来源不明的过期仍记 `SearchResultStale`；整场 `controlMode` 不用于推断某一次过期的原因。
- 顶层 `schemaVersion` 保持 2。`worldlineComparison.comparisonVersion=2` 使用 `trigger=ManualResearch` 表示实机前缀接重算后缀，`trigger=ActualVictory` 表示经 `CombatWon` 确认的实战胜利。两端使用 `anchorCheckpointId`、`currentCheckpointId`、`anchorTurnNumber`、`currentTurnNumber`，共享六条检查点上限。`anchorEngine=csharp`，重算的 `currentEngine=csharp`，实战胜利的 `currentEngine=null`。`prefixParityVerified` 表示已验证前缀一致性，`playerDivergenceEvent` 指向首次玩家偏离的原生事件。
- `anchor` 和 `candidate` 记录 `netEconomicValueCenti`、`netPersistentHpDeltaCenti`、`netPotionOpportunityCostCenti`、`combatEndedTurn`、`survives`、`endPlayerHp`、`endPlayerMaxHp`、`postCombatMonotoneHeal` 和 `forfeitsEncounterGold` 等终局指标。`deltas.netEconomicValueCenti`、`netPersistentHpCenti` 和 `netPotionOpportunityCostCenti` 均为候选减锚点，`rawHpLossReduction` 为锚点战损减候选战损。净值增加时发送 `Improved`，保命或资源保全优先胜出且净值差小于等于零时发送 `ResourceTrade`。两类报告均保留真实差值，`hasResourceTradeoff` 和 `pureParetoDominance` 供展示和筛选。
- `ManualResearch` 同时提供旧筛选使用的 `comparisonKind=projected_comparison`、`manualProjectionComparison` 和 `hpLoss.kind=manual_projection`。预测总战损满足 `reduction=before-after`，整场预计总用药满足 `additionalPotionCount=max(0,current-previous)`、`potionHpCost=9*additionalPotionCount`、`potionAdjustedHpReduction=reduction-potionHpCost`。`ActualVictory` 的经济量由 `worldlineComparison` 提供。
- `bundle` 声明包结构版本及 `checkpointIndexPath=replay/checkpoint.json`。元数据筛选与恢复成功是不同概念，是否能恢复须由回放工具验证。

## 上传与后端

multipart 字段：`report`（ZIP）、`metadata`（与包内 report.json 内容一致）、`submissionId`（等于 reportId）、`description`（等于 playerDescription）、`contact`。沿用 X-CombatSolver-Key，ZIP 上限 128 MiB，元数据上限 256 KiB。服务端检查 ZIP 路径、重复项、展开总量和元数据一致性；不解压玩家文件到应用目录。

新提交返回 201；相同报告 ID、文件内容、元数据及联系方式重试返回 200 和同一回执；编号被不同内容占用返回 409。回执含 id、submissionId、sizeBytes、receivedAt、storedAs、duplicate。客户端只在确认编号和实收大小后显示成功，失败保留本地包。

HTTPS 地址为 `https://43.249.195.13:10289/api/v2/reports`。客户端固定证书 SHA-256，同时校验名称和有效期；不继承游戏代理、不接受重定向。

后台按 Mod/游戏版本、战斗、怪物、角色、战斗类型、操作方式、异常类型、战损下降范围、楼层范围、进阶和计划外重算次数组合筛选，可按时间、战损下降或重算次数排序。未知值与零分开；数值筛选排除未知值。列表、分页、批量下载和批量删除共用一个筛选契约。

汇总 ZIP 包含 `index.json`（报告清单、元数据、文件可用性）、`反馈汇总.csv` 和 `reports/<reportId>.zip`。被清理的文件在清单中显式标为不可用，元数据仍保留。后端迁移旧数据库只新增可空列与索引，不臆测旧报告缺失字段。

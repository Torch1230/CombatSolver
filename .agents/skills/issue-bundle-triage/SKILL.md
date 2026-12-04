---
name: issue-bundle-triage
description: Triage CombatSolver player issue ZIPs, combat bug reports, replay bundles, or minimal fuzz/soak repro files using Agent API, bundle_triage.py, OfflineSearchHarness, and Vast.ai batch screening.
---

# Issue Bundle & Bug Report Triage

收到玩家上传的问题包 ZIP、战斗记录或 `fuzz`/`soak` 最小复现 JSON 时使用本指南，用最短路径过滤噪音并定位根因。

## 0. 优先走 `/api/agent/v1` 或 `bundle_triage.py` 预筛（禁止手工 SSH 拉全库）

拉取后台报告时，严禁手工 SSH 翻库或整库下载后再逐包解压：

1. **API 预筛与分流**：优先通过 `combatsolver-reports` / `/api/agent/v1` 执行过滤查询：
   - `GET /api/agent/v1/reports/stats` 一次拿全局分桶（原版/第三方、有无托管部署、异常分组、游戏模式）；
   - `GET /api/agent/v1/reports?version=<ver>&vanilla_only=true&has_solver_deploy=true&triage_status=open&dedup=session&compact=true` 直接剔除第三方 Mod、修改器/移动端与纯手操误报；
   - `GET /api/agent/v1/reports/{id}/triage-summary` 免下整包查看首因报错、Mod 清单与事件计数；
   - `POST /api/agent/v1/reports/batch-download` 批量打包拉取过滤后的目标集合。
2. **端到端分诊脚手架（推荐）**：
   ```powershell
   python tools/search/bundle_triage.py fetch --version <ver> --vanilla-only --triage-status open --out .local/tool-tasks/triage-<tag>
   python tools/search/bundle_triage.py inspect --dir .local/tool-tasks/triage-<tag> --dedup
   python tools/search/bundle_triage.py screen --dir .local/tool-tasks/triage-<tag> --mode lockstep-only --slot triage
   python tools/search/bundle_triage.py report --dir .local/tool-tasks/triage-<tag>
   ```

## 1. 权威包内路径与字段大小写速查表

隔离解压单个手工问题包时放入仓库忽略目录 `.local/tmp/<bundle-name>/`（排查完清理）。包内关键文件、用途与字段命名约定如下：

| 包内路径 | 命名风格 | 权威用途与关键字段 |
| --- | --- | --- |
| `triage-summary.json` | `camelCase` | 新包顶层单文件预筛摘要：`modelHashMatchesVanilla`、`installedMods`、`suspiciousEnvFlags`、`solverDeployCount`、`eventOriginCounts`、`replanCounts`、`firstError` |
| `report.json` | `camelCase` | `schemaVersion=2`、`modVersion`、`gameVersion`、`combat.{sessionId,encounterId,characterId,gameMode,engineBackend,controlMode}`、`classification.{unexpectedReplans,issues}`、`worldlineComparison`、可选 `triage` 预筛块 |
| `diagnostics/environment.json` | `camelCase` | OS/架构/移动端标识、加载程序集清单（新包 v3 过滤动态补丁并单列 `installedMods`/`nonSystemThirdPartyAssemblies`/`suspiciousAssemblies`/`suspiciousEnvFlags`；旧包 `loadedAssemblies` 含大量 `DMDASM.*.Cecil` 动态噪音，筛查时须过滤） |
| `diagnostics/replan-audit.txt` | 纯文本 `k=v` | `searches`/`reused`/`restored`/`state_mismatch` 及新版 `deploys`/`solver_actions`/`player_actions`/`system_actions`/`engine`，一眼区分纯手操误报（`deploys=0`）与托管漂移 |
| `diagnostics/combat-state.json` | `camelCase` | 根状态摘要、`exactContinuationState` 及 `exactContinuationStateRejection` |
| `diagnostics/logs/index.json` | `camelCase` | **仅包含**独立日志范围、记录数量与写盘错误/不完整标记（不含错误分类、版本或 Mod 列表） |
| `diagnostics/logs/combat/000.jsonl` | 旧包 **PascalCase** / 新包 `camelCase` | 当前/最近战斗详细日志（`Time`/`Level`/`Message` 或 `time`/`level`/`message`），脚本解析一律使用大小写不敏感匹配 |
| `replay/checkpoint.json` | `camelCase` | 检查点索引、`build.mods` 与 `recording.inputOrigins.{player,solver,system}` |
| `replay/current/recording/origin.json` | `camelCase` | 战斗原始种子与 `modelIdHash`（战后导出目录为 `replay/recent/`） |
| `replay/current/recording/events.jsonl` | **PascalCase** | 原生输入事件流（`Sequence`/`Origin`/`Payload`），读取保持大小写不敏感 |

### 四步静默降噪与归因分流

1. **原版内容与注入环境核查**：比对 `modelIdHash` 与当前游戏原版哈希；检查 `suspiciousEnvFlags` 与洁净程序集清单，优先剥离内存注入修改器（`TrDotNetIPC_*`、`WeMod*`、`FLiNG`）、移动端移植（`STS2Mobile`）及改写时间线/回合队列的第三方 Mod（`HoldYourTurn`、`UndoAndRestart`、`AncientSL` 等）。
2. **剔除纯手操与正常续算噪音**：过滤 `deploys=0` 且 `playerActionCount > 0` 的纯手操误报，以及 `unexpectedReplans == 0 && issues == []` 仅含正常 `continuation_missing` 的时间上限续算包。
3. **按战斗去重**：按 `combat.sessionId` 与首个错误/差分签名归并重复上报。
4. **按层分流**：
   - 锁步差分 / `state_mismatch` / `deployment_drift` → 排查 `HotKernel` 语义或 `NativeChoiceRuntime` 实例匹配；
   - `BetterWorldline` / 搜索卡顿 / 超时或劣质路线 → 排查 `HotSearch` 剪枝/评分/预算或 `HotPotionPolicy`。

## 2. 用 `OfflineSearchHarness` 复现与 Vast.ai 批量分流

绝大多数战斗语义与路线问题**不需要启动 Godot 实机**。严格遵守本机与 Vast.ai 分流铁律：

- **本机仅做单包或 `<=3` 包秒级复现**（本机游玩期编译加 `-m:2`，单包搜索限 `--dop 2`）：
  ```powershell
  # 1) 单包纯锁步体检（跳过 Turn-1 搜索，秒级出差分）
  OfflineSearchHarness.exe --replay-bundle .local/tmp/bundle.zip --lockstep-only --dump-diff .local/tmp/diff.json

  # 2) 单包完整锁步 + 部署复现（本机限 --dop 2）
  OfflineSearchHarness.exe --replay-bundle .local/tmp/bundle.zip --lockstep-actions --deploy --dop 2 --dump-diff .local/tmp/diff.json

  # 3) Fuzz / Soak 最小复现 JSON
  OfflineSearchHarness.exe --replay-fuzz .local/tmp/repro.json
  ```
- **`>3` 包或批量 `--deploy` 强制上 Vast.ai（严禁本机 `--dop 8` 抢核，严禁 Vast.ai 用 `1w`）**：
  ```powershell
  # 批量锁步体检（16w × dop 4 按文件大小 LPT 分片，52 包 <20s）
  python tools/search/vast_runner.py batch-bundles --bundles .local/tool-tasks/triage-<tag>/bundles --mode lockstep-only --workers 16 --dop 4 --slot triage

  # 批量部署复现（16w × dop 4，严禁 --workers < 4）
  python tools/search/vast_runner.py batch-bundles --bundles .local/tool-tasks/triage-<tag>/bundles --mode deploy --budget-ms 15000 --workers 16 --dop 4 --slot triage
  ```
- 排查特定搜索配置差异时，可在 `--replay-bundle` 后附加 `--profile` / `--beam` / `--nodes` / `--potion-policy` / `--no-rollout`，或设 `OFFLINE_HARNESS_TRACE_SEARCH_MEMBERS=1` 追踪各束成员表现。

## 3. 按需启用无头实机验证

仅当离线复现无法覆盖问题（例如 Godot 场景生命周期、界面显示异常、实机出牌动画时序）且**本机未运行可见 `SlayTheSpire2.exe`** 时，再调用无头测试入口：

```powershell
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ReplayBundlePath .local/tmp/bundle.zip -CleanupInstanceOnExit -TimeoutSeconds 120
```

排查结束后简洁汇报：**已确认根因**（归属层与精确代码位置）、**复现与筛查统计**（过滤掉的第三方/纯手操数量、离线或集群差分指标）、以及**最小修复方案**（或明确标明因非原版环境无法复现的范围）。

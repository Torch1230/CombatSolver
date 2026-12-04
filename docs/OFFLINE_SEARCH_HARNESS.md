# OfflineSearchHarness 离线搜索与校验宿主

`tools/search/OfflineSearchHarness` 直接在纯 .NET 进程内引导游戏静态表与 Mod 运行时，脱离 Godot 界面驱动 `HotRootBuilder`、`HotCombatEngine` 与 `HotSearchCoordinator`。日常开发、内核校验、差分测试与 A/B 调优均优先使用本工具。

## 1. 构建与位置

```powershell
# 本机游玩期统一带 -m:2 控核编译
dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -m:2
```

由 `tools/Directory.Build.props` 指定的默认输出可执行文件为：
`.local/tool-build/OfflineSearchHarness/bin/Release/net9.0/OfflineSearchHarness.exe`（Linux/macOS 为同目录无 `.exe` 或 `dotnet .local/tool-build/OfflineSearchHarness/bin/Release/net9.0/OfflineSearchHarness.dll`）。

也可直接执行 `--help` 查看完整内置说明：
```powershell
.local\tool-build\OfflineSearchHarness\bin\Release\net9.0\OfflineSearchHarness.exe --help
```

## 2. 快速自检与回归子命令

| 命令 | 用途 |
| --- | --- |
| `--check-hot-layout` | 校验 `CombatHotState` / `HotStructs` 非托管布局、Pack/Unpack 往返与容量上限（毫秒级） |
| `--audit-hot-coverage` | 枚举当前单人全实体与 `HotKernel` 规则覆盖、反射字段审计 |
| `--verify-hot-import` | 实机 `sts2.dll` 原版导入回归校验（覆盖 `HotKernel/Import/` 精度与字段映射） |
| `--verify-r5-harness` | R5 离线宿主基线回归校验 |
| `--dump-high-risk-pool` | 打印高风险池三级分类（Tier 0 Excluded / Tier 1 Moderate / Tier 2 UltraHighRisk） |
| `--verify-hot-parity [--gate A\|B\|C] [--dop N]` | 校验 Gate A（19 根捕获）、Gate B（多回合自洽与 `DOP=1/N` 确定性）、Gate C（微基准） |
| `--verify-strategy-policies` | 端到端校验 31 项策略合同（11 项局外成长、成长开关、卡遗物/肉块、偷窃遭遇与 `BrightestFlame` 等） |

## 3. 差分模糊与实机部署压测

- **`--fuzz-combat`**：在原版实况状态与 `HotKernel` 之间执行覆盖引导单人差分模糊（多场压测建议通过 `tools/search/vast_runner.py fuzz` 在 Vast.ai 分片执行）。
  ```powershell
  OfflineSearchHarness.exe --fuzz-combat --fights 500 --seed 4026 --phase high-risk --max-turns 30 --dump-dir .local\tmp\fuzz
  ```
  - `--phase` 支持：`all` | `sweep` | `synergy` | `high-risk`（80% Tier2 / 20% Tier1）
- **`--replay-fuzz <repro.json>`**：本机秒级确定性回放 `--fuzz-combat` 或压测导出的单个最小复现包。
- **`--soak-deploy`**：整场运行“搜索 → 实机部署 → 跨回合续用”链路，统计计划外重算（目标为 0）与部署失败（200 场压测建议通过 `tools/search/vast_runner.py soak` 在 Vast.ai 跑 `32w × dop 4`）：
  ```powershell
  OfflineSearchHarness.exe --soak-deploy --fights 200 --seed 4026 --pool high-risk --profile Medium --dop 4 --out .local\tmp\soak
  ```
  - 常用选项：`--pool all|high-risk`、`--profile Medium|High`、`--dop`、`--budget-ms`、`--only-fight <idx>`、`--dump-outcomes <path>`。

## 4. 问题包回放、语料评测与成对 A/B 对比

- **`--replay-bundle <zip>`**：纯 .NET 单包问题排查、锁步差分与部署审计（本机游玩期搜索限 `--dop 2`）：
  ```powershell
  # 仅做锁步一致性体检（跳过强制 Turn-1 搜索，单包秒级完成）
  OfflineSearchHarness.exe --replay-bundle .local\tmp\bundle.zip --lockstep-only --dump-diff .local\tmp\diff.json

  # 锁步 + 完整部署复现
  OfflineSearchHarness.exe --replay-bundle .local\tmp\bundle.zip --lockstep-actions --deploy --dop 2 --dump-diff .local\tmp\diff.json
  ```
- **`--batch-bundles <dir-or-manifest.json>`**：单进程仅引导一次 `sts2.dll` 热跑多份问题包，单包异常独立捕获不中断整批：
  ```powershell
  OfflineSearchHarness.exe --batch-bundles .local\tmp\bundles --lockstep-only --skip-mod-mismatch --shard 0/16 --out-jsonl .local\tmp\per.jsonl --summary-json .local\tmp\summary.json --dump-diff-dir .local\tmp\diffs
  ```
  - 支持 `--lockstep-only` / `--deploy`、`--skip-mod-mismatch`、`--shard <idx>/<total>`（按文件大小 LPT 降序分片防长尾）、`--profile`、`--dop`、`--budget-ms`、`--out-jsonl`、`--summary-json`、`--dump-diff-dir`；超过 3 包时通过 `tools/search/vast_runner.py batch-bundles` 在 Vast.ai 跑 `16w × dop 4`。
- **`--bench-corpora`**：真实固定根语料批量基准（`--tier all|dev|holdout`、`--slice`、`--profile`、`--beam`、`--nodes`、`--dop`、`--budget-ms`、`--search-mode`、`--potion-policy Smart|Disabled`、`--stop-at-zero-loss`、`--filter`、`--dump-outcomes <path>`）。
- **`--bench-choices`**：Stage 8D 高分支选牌与回合准备基准（`--profile`、`--beam`、`--nodes`、`--dop`、`--budget-ms`、`--filter`、`--strict`、`--dump-outcomes <path>`）。
- **`--bench-player-corpus <manifest.json>`**：玩家击败求解器真实语料批量评测（`--split all|dev|holdout`、`--tier`、`--slice`、`--limit`、`--deploy`、`--no-rollout`、`--dump-outcomes <path>`）。
- **`--eval-specs` / `--eval-stdio`**：按规格清单文件或标准输入/输出流批量评估战斗场景，供离线训练与评估流水线复用常驻进程。
- **`--compare-outcomes <base.json> <cand.json> [--out PATH] [--check-exact] [--gate]`**：成对对比两次评测的经济价值 `V`、胜率、战损、中位/`p90` 延迟与重算变化。
- **`--compare-quality-batch <baseDir> <candDir>`**：成对对比两批离线质量产物目录。

离线求解问题包或玩家语料时，可以设置 `OFFLINE_HARNESS_TRACE_SEARCH_MEMBERS=1` 输出各搜索成员的束宽、停止原因、节点数、当前最佳路线净值与进程累计峰值 RSS。该设置保留命令行指定的 DOP。

## 5. 单根即时求解（无子命令前缀）

直接指定角色与遭遇或生成的测试请求 JSON，执行单次根捕获与搜索：

```powershell
OfflineSearchHarness.exe --character IRONCLAD --encounter GREMLIN_NOB --ascension 20 --profile Medium --dop 2 --potion-policy Smart --out .local\tmp\run1
```

常用参数：`--request <json>`、`--seed <str>`、`--act-index <0..2>`、`--profile`、`--beam`、`--nodes`、`--card-branches`、`--pile-branches`、`--hand-branches`、`--dop`、`--budget-ms`、`--potion-policy`、`--search-mode`、`--stop-at-zero-loss`、`--no-rollout`、`--production-budget`、`--measure-phases`、`--milestone M1|M2`、`--workspace <dir>`、`--out <dir>`、`--language <code>`、`--verbose-game-log`。

## 6. Vast.ai 集群分片与本机并发铁律

- **多用例一律上 Vast.ai（`tools/search/vast_runner.py`）**：统一支持 `touchstone`（`16w × dop 4`）、`full219`（`24–32w × dop 4`）、`soak`（`16–32w × dop 4`）、`fuzz`（`16–32w × dop 4`）、`batch-bundles`（`16w × dop 4`）、`gates-dop8`（`4w × dop 8`）以及 `status` / `clean` 运维命令，内置 3-band 64 核 `flock` 互斥与双端 SHA-256 校验。
- **反 `1w` 铁律**：严禁在 Vast.ai 192 核主机使用 `1w` 串行跑多用例；`tools/search/vast_runner.py` 对多用例模式默认拒绝 `--workers < 4`（仅单步排障允许显式 `--allow-serial-debug`）。
- **本机游玩期保护**：当玩家正在运行可见 `SlayTheSpire2.exe` 时，本机只跑 `-m:2` 编译、`--check-hot-layout`、单个 `--replay-fuzz` / `--replay-bundle --lockstep-only`（搜索限 `--dop 2`）；凡 `>3` 包、200 场 soak、500 场 fuzz、全量语料或 `--verify-hot-parity --dop 8` 一律走 `vast_runner.py`。
- **多代理串行构建与目录隔离**：并行运行多个进程时不在 Worker 内重复执行 `dotnet build`，由协调器统一构建后分派，并通过 `--out` / `--dump-outcomes` / `--dump-dir` / `--workspace` 隔离在各自 `.local/tool-tasks/<task>/` 子目录下。

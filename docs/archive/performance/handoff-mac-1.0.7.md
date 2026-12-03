# CombatSolver 1.0.7 — Mac 过夜冲刺交接作战手册（Wave 6 Handoff）

> **用途**：供 Mac 端 Antigravity 秒级接棒，在 `1.0.7` 基线上零踩坑衔接 Vast.ai 192 核集群，向 **`0.x` 同起点 98/98 全胜平** 与 **`1.x` 瀑布巨兽群翻胜** 发起 Wave 6 冲刺。
> **文档落盘建议（`verify-documentation.py` 合规）**：最终提交进 Git 时建议放 **`docs/archive/performance/handoff-mac-1.0.7.md`**（备选 `docs/archive/development/handoff-mac-1.0.7.md`）。原因：`tools/inspection/verify-documentation.py` 对普通跟踪文档强制限额 `500 行 / 64 KiB`，仅 `docs/archive/` 与 `docs/releases/` 豁免体积上限；且**所有** `.md`（含 `docs/archive/`）都会被校验相对 Markdown 链接是否存在，因此文中所有仓库与 `.local/` 路径均使用反引号纯文本，**严禁**写指向 `.local/` 的相对链接，也**严禁**往 `AGENTS.md` 写临时任务注记（触发 `temporary task note in rules` 报错）。

---

## 1. 1.0.7 当前基线与核心进展

### 1.1 `main` 提交链（最新在前）

| Commit | 概要 |
| --- | --- |
| `v1.0.7` | `release(1.0.7): version bump, 1.0.7 release notes & Mac handoff` |
| `ad47541d` | `feat(ui): add one-click submit button and golden styling to better-worldline banner` |
| `effb082a` | `feat(hotsearch): Wave 5 zero-alloc IntroSort, EnemyDist/DeckStruct 2-tier SigCap & mid-turn potion-bucket guard`（219 场终验 `wave45_final_219` 搜索内核基线） |
| `8ed7c38d` | `feat(hotsearch): Wave 4D checkpoint re-rooting suffix LNS with T0 replay verification` |
| `0dbf91b4` | `feat(hotsearch): Wave 4A compaction telemetry, W960+ zero-paid/paid rescue, structural spillover dedup, ExtraTurn guard & clean-win stop` |
| `1eb0541c` | `docs(agents): set gpt-6.2-sol review default and CombatSolver fast-slow dual track` |
| `23109e6a` | `chore(harness,docs): add Stage 4 DOP parity, WidenAfter & relocation checks, member tracing, and potion overrides`（Wave 3B 干净基线） |

- **终验产物 SHA-256 严格一致（`effb082a` 本机 Release = Vast.ai `portable_wave45_final_219` = `repo_mirror_wave45_final_219`）**：
  - `CombatSolver.dll`：`f2f1eab448cfa56e9b2be3e63242bb33679390d2a6b9370895f19be70e800c33`
  - `OfflineSearchHarness.dll`：`8ca95bd95b83128fed1c239c6acaa7ec16494e38f07bb9b490ae506434beaaf3`

### 1.2 里程碑战绩演进（Vast.ai `Medium / 15s / Coordinator / Smart / dop=4`）

| 指标切片 | `1.0.6` (`06b87b28`) | Clean W3B (`23109e6a`) | Wave 4A (`wave4a_full219`) | `effb082a` 39 场试金石 (`wave45_w5_ts`) | **`effb082a` 219 场终验 (`wave45_final_219`)** |
| --- | ---: | ---: | ---: | ---: | ---: |
| **总胜场 / 硬错 / 重算** | `197/219 (90.0%)` / 0 / 0 | `202/219 (92.2%)` / 0 / 0 | `205/219 (93.6%)` / 0 / 0 | `27/39` (0.x `23/24`, 1.x `4/15`) / **0 / 0** | **`207/219 (94.5%)` / 0 / 0**（vs 1.0.6 **+10 胜**，vs 3B **+5 胜**，vs 4A **+2 胜**，**0 胜转败**，远端墙钟 `342.49s`） |
| **`0.x` 全量 135 场** | `131/135 (97.0%)` · 均损 `17.04` · `69.6% ≥ 人类` | `132/135 (97.8%)` · 均损 `14.33` · `78.5% ≥ 人类` | `133/135 (98.5%)` · 均损 `13.72` · `82.2% ≥ 人类` | 24 场核心 `23/24` | **`134/135 (99.3%)`** · 均损 **`12.93`** / 均 V **`-11.98`** · **`83/33/19 (85.9% ≥ 人类)`**（vs 3B `39/95/1`，仅 `PB-044 -0.30V`） |
| **`0.x` 同起点 98 场 (`ready=True`)** | 胜 `95/98` · 落后 `28` (`71.4% ≥ 人类`) | 胜 `95/98` · 落后 `19` (`80.6% ≥ 人类`) | 胜 `96/98` · 落后 `15` (`84.7% ≥ 人类`) | 22 场同起点 `Beat 7 / Tied 5 / Behind 10`（19→10 翻盘 9 场） | **胜 `97/98 (99.0%)` · `61 优 / 27 平 / 10 落后 (89.8% ≥ 人类)`** · 均损 **`12.23`** / 均 V **`-11.62`**（净超人类 **`+4.73`**，vs 1.0.6 落后 `-18` 场） |
| **`0.x` Holdout 同起点 (31)** | `31/31` · 落后 `9` (`71.0%`) · 均损 `13.06` | `31/31` · 落后 `3` (`90.3%`) · 均损 `11.45` | `31/31` · 落后 `3` (`90.3%`) · 均损 `10.55` | 7 场试金石全胜（剩 `PB-051`/`PB-120` 落后） | **`31/31 (100%)` · `21 优 / 8 平 / 2 落后 (93.5% ≥ 人类)`** · 均损 **`9.32`** / 均 V **`-9.82`**（vs 3B/4A 均 **0 退步**；全 41 场 `41/41`, `90.2% ≥ 人类`） |
| **`1.x` (`miaovps`, 49)** | `32/49 (65.3%)` · 均 V `-26.96` | `35/49 (71.4%)` · 均 V `-17.07` | `37/49 (75.5%)` · 均 V `-14.36` | 15 场核心子集 **`4/15`**（`M1X-15`/`M1X-24` 翻胜） | **`38/49 (77.6%)`**（vs 1.0.6 **+6 胜**，vs 3B **+3 胜**，**`38/3/8 (83.7% ≥ 人类)`**，均 V **`-13.64`**，剩 11 未胜） |
| **`corpora` (18) / `choices` (17)** | `17/18` · `17/17` | `18/18` · `17/17` | `18/18` (`corpora` 墙钟 `211.9s`) · `17/17` | — | **`18/18`（vs 3B `4/14/0`）· `17/17 (100%, p50 21.9ms)`**；零损早停：`dev-10` `15010→3049ms (-79.7%)`、`holdout-00` `9919→4297ms (-56.7%)`、`holdout(5)` p95 `13992→12867ms (-1.12s)`、`holdout-04` `V -72→-70`，总墙钟 **`194.33s (-17.5s)`** |
| **远端确定性 & 策略门禁** | PASS | PASS | PASS | `--check-hot-layout` PASS | **全部 PASS（0 失败）**：本机 Release `-m:2` 0 警 0 错、`--check-hot-layout` 9/9 (`126ms`)、`verify-refactor-boundaries.ps1` OK、`run-independent-checks.py` 7/7；Vast.ai `--verify-strategy-policies` **31/31 (5/5, 18.0s)**、`--verify-hot-parity --dop 8` **ALL GATES PASSED**（Gate A `19/19`、Gate B1 `246 steps/6 chars`、Gate B2 `DOP=1==8` + `15s..600s` 严格前缀单调 + `Stage4 w960` + `SuffixLNS`、Gate C **`0.0 B/step`**, `0.62 us/step`, `1,610,596 trans/s`） |

> **本轮已攻克的 9 场 `0.x` 同起点 + 3 场 `1.x` 翻盘战果（`23109e6a → effb082a`，全量 219 场 0 胜转败、Holdout 0 退步）**：
> - **`0.x` 9 场翻盘（`Behind → Beat/Tied`）**：`PB-002` (`-13.90 → -10.85 Beat`, +2.80 vs 人类)、`PB-057` (`-23 → -14 Beat`, +3.0)、`PB-058` (`LOSS -36 → WIN -29 Tied`)、`PB-086` (`LOSS -4.8 → WIN -5.6 Beat`, 0 DS vs 人类 -90.4)、`PB-089` (`-32 → -23 Beat`, +8.0)、`PB-113` (`-9 → -3 Tied`, 0 药)、`PB-118` (`-37 → -14 Tied`)、`PB-124` (`-34 → -18 Beat`, +6.0)、`PB-125` (`-6 → -4 Tied`, 1.1s)；另有 `PB-094` (`holdout` 同起点 `Tied → Beat`, `-32 → -18`)、`PB-030` (`Tied → Beat`)、`PB-043` (`Behind → Beat`, `-59 → -33`)。
> - **`1.x` 翻胜**：`M1X-15` 与同种子重复 `M1X-31`（`LOSS → WIN 29h/1p -19.15 T12`）、`M1X-24`（`LOSS → WIN 24h/0p -24.00 T5`，全集唯一 `old_solver_won=True` 样本彻底收复）。
> - **相对 Wave 3B 全量 219 场仅有的 3 处非败退步**：`PB-044` (`W→W`, `dV=-0.30`)、`M1X-09` (`W→W`, `dV=-3.00`，15s 截断波动)、`M1X-28` (`L→L`, `eHP 504→535`)。

### 1.3 三大已落地核心机制与 Stage 4 调度总图

1. **Wave 4A (`0dbf91b4`) — 零退化扩容、无胜专救与早停止血**（`CombatHotState.cs` / `HotHash.cs` / `HotBeamRetention.cs` / `HotParallelExpander.cs` / `HotSearchCoordinator.cs`）：
   - 压缩遥测与 Stage 4 单调扩宽（`W640 → W960 → W1280 → W1600 → W1920`，`zeroPaidIndex` 纯零药加宽轨）；
   - **`!CleanWin()` 专属双救火通道**（仅在基线 `Balanced W640` 仍未获干净胜时运行，零干扰已胜局）：① `W640 Balanced (paidPhaseOverride: true)` 释放 Bucket 0 救多药爆发局（翻胜 `PB-086`）；② `W640 Balanced (enableStructuralDedup: true)` 结构溢出防克隆（翻胜 `M1X-24`）；
   - `ExtraTurn` 回合跃迁保护、`HasCleanZeroLossPortfolioWin` 干净无损早停（实测 `dev-10` 降 `-79.7%`、`holdout-00` 降 `-56.7%`）与 Stage 3 `SmallTreeWin` 重锁。
2. **Wave 4D (`8ed7c38d`) — 自动化检查点重根与后缀局搜 (`HotSuffixLns.cs` + `HotSearchCoordinator.cs`)**：
   - 在 `HotNodeArena` 重置前抽取 `bestTrace` 与至多 1 条 T1 结构指纹不同的 `secondaryTrace`（纯 `(HotAction[], HotChoiceSelection[][])`）；
   - `HotSuffixLns.TryReplayPrefixCheckpoint` 从原始 T0 根逐动作重放至 T1/T2 干净回合初，保留原始 T0 `hotPolicy` 与 `rootPotionCosts` 经济口径；
   - **严格仅胜线晋升 + T0 全程重放门禁**（`TryVerifyJoinedRouteFromRoot`）：拼接 `prefix + suffix` 从 T0 完整重放，核验全部经济字段完全一致且严格更优方才物化，绝不用未胜 ongoing 覆盖败局（攻克 `PB-124`、`PB-113`、`PB-118`、`PB-089`、`PB-057` 等）。
3. **Wave 5 (`effb082a`) — 0 分配 `IntroSort`、双层 `EnemyDist/DeckStruct SigCap` 与分回合药水桶保护**（`HotBeamRetention.cs` / `HotEvaluator.cs` / `HotNodeArena.cs` / `HotSearchCoordinator.cs`）：
   - 用泛型 0 分配 `IntroSort<TComparer>` 替换装箱 96 B/次的 `Span.Sort`（`PruneLayer` 严格 **0 B** 分配）；
   - 新增 `uint EnemyDistSig`（分敌 HP/格挡/Debuff 多重集，解决多敌总血量撞车）与 `uint DeckStructSig`（手/抽/弃/耗/能力/球/星/箭顺序无关多重集，不碰 `CardUid`/`Rng`，基线路径默认关闭 0 开销）；
   - 双层 `SigCap`（`maxFineClones=2`, `maxCoarse=5/6 mid, 6/8 shortlist, 3 final`）+ 分回合 Floor+Merit 药水桶（T1–T2 锁定 `bkt0` 防抢早药，T3+ `bkt0 >= 25%` + `bkt1+ >= 65%` 其余按 `PrimaryScore` 竞争，直接翻盘 `PB-002 -13.90 → -10.85 Beat`）；
   - **当前 Stage 4 严格前缀单调顺序（`HotSearchCoordinator.cs:1259-1400`，零 wall-clock 分支）**：
     `BaseScoreOnly W240 → Bal W480 → Setup W480 → Offense W320 → [若 CleanWin: Wave 4D Phase 1 (T1/T2 Suffix LNS)] → Bal W640 → [若新增/改进 CleanWin: 4D Phase 1 补跑] → [若 !CleanWin: 4A paidPhase 专救 → 4A structuralDedup 专救] → [若 CleanWin: Wave 5 Enhanced (Bal320/Setup480/Bal640)] → W960..W1920 阶梯扩宽 (含 zeroPaidIndex + 4D deepPhase + 未胜局后置 Wave 5)`。

---

## 2. Mac 端接棒速查（0 踩坑）

### 2.1 第一坑预警：macOS 参考 DLL 与未跟踪 `local.props`

`CombatSolver.csproj` 和 `tools/search/OfflineSearchHarness/OfflineSearchHarness.csproj` 在非 Windows 上默认寻找 `$(HOME)/.local/share/Steam/.../data_sts2_linuxbsd_x86_64/sts2.dll`，这在 macOS 上**不存在**（且 Mac 可能根本未装游戏）。两份 `.csproj` 都会自动 `<Import Project="./local.props" Condition="Exists('./local.props')" />`（且 `local.props` 已在 `.gitignore` 中）。

**零装游戏一键准备（只需跑一次，直接从 Vast.ai 拉取只读参考 DLL）**：
```bash
# 在 Mac 仓库根目录执行（例如 ~/dev/CombatSolver）
mkdir -p .local/mac-refs/sts2_data .local/mac-refs/ritsu_compat

SSH_OPTS="-o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=3"
scp $SSH_OPTS -P 37590 \
  "root@217.171.200.22:/workspace/cs-bench/portable_wave3b_clean_23109e6a/sts2_data/{sts2.dll,0Harmony.dll,GodotSharp.dll}" \
  .local/mac-refs/sts2_data/
scp $SSH_OPTS -P 37590 \
  "root@217.171.200.22:/workspace/cs-bench/portable_wave3b_clean_23109e6a/ritsu_compat/STS2-RitsuLib.dll" \
  .local/mac-refs/ritsu_compat/

cat > local.props << 'EOF'
<Project>
  <PropertyGroup>
    <Sts2DataDir>$(MSBuildThisFileDirectory).local/mac-refs/sts2_data</Sts2DataDir>
    <RitsuLibDir>$(MSBuildThisFileDirectory).local/mac-refs/ritsu_compat</RitsuLibDir>
    <RitsuWorkshopRoot>$(MSBuildThisFileDirectory).local/mac-refs/ritsu_none</RitsuWorkshopRoot>
  </PropertyGroup>
</Project>
EOF
```
> 若 Mac 已通过 Steam 安装 STS2 与 RitsuLib，也可将 `<Sts2DataDir>` 指向 macOS Steam 目录内含 `sts2.dll` 的目录即可。注意仓库需 **.NET 9 SDK**（`dotnet --list-sdks` 核对 `9.0.x`）。

### 2.2 macOS 本地纯托管 Release 编译（产物直传 Vast.ai Linux 运行）

C# 编出的 `CombatSolver.dll` 与 `OfflineSearchHarness.dll` 是纯平台无关 IL，**macOS（含 Apple Silicon M 系列）编译的 DLL 可直接 `scp` 上传 Vast.ai x86_64 Linux 跑满 192 核**：
```bash
dotnet build CombatSolver.csproj -c Release \
  -p:CopyModOnBuild=false \
  -p:BuildRustCombatKernelOnBuild=false \
  -p:StageRustCombatKernelEnabled=false

dotnet build tools/search/OfflineSearchHarness/OfflineSearchHarness.csproj -c Release
```
- 产出路径（上传这两个 DLL，可选带 `.pdb`）：
  - `.godot/mono/temp/bin/Release/CombatSolver.dll`
  - `.local/tool-build/OfflineSearchHarness/bin/Release/net9.0/OfflineSearchHarness.dll`
- 本地静态合规检查（macOS 原生可跑）：
  - `python3 tools/inspection/verify-documentation.py`
  - `python3 tools/testing/run-independent-checks.py`
  - 架构边界：`pwsh -NoProfile -File tools/inspection/verify-refactor-boundaries.ps1`（如 Mac 未装 `pwsh`，只读核对 `src/HotSearch/` 不引入 `Godot`/UI/运行时依赖即可）

### 2.3 Vast.ai SSH 配置与严守红线

- **连接信息**：`root@217.171.200.22`，端口 `37590`。
- **强制防挂死 SSH 参数（所有 `ssh`/`scp` 必带，防止 TCP 静默卡死）**：
  ```bash
  SSH_OPTS="-o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=3"
  ```
- **绝对红线**：
  1. **严禁触碰 `/workspace/deckprofiler/`**（独立 GPU 训练仓库），严禁 `-L 8080`；
  2. **严禁直接覆盖只读模板目录**：使用 `cp -al` 硬链接克隆 `portable_wave3b_clean_23109e6a` 与 `repo_mirror_wave3b_clean_23109e6a` 后，**必须先 `rm -f` 目标 DLL 再解包覆盖**，否则会通过硬链接污染只读模板 inode！
  3. **远端后台启动与轮询必须拆为两条独立 SSH**（`nohup setsid ... </dev/null >nohup.log 2>&1 &` 立即返回，再单独 SSH 查 `exit_code.txt`）；
  4. **显式解释器与临时目录**：远端统一用 `/venv/main/bin/python`，每次任务用独立 `TMPDIR=/dev/shm/cs-bench-<tag>` 并在 `trap` 中清理；
  5. **防脚本踩坑提示**：仓库 `.local/` 不在 Git 中（Mac 新克隆无 `.local/tool-tasks/fast-screen/vast_touchstone.py`，且旧 `vast_touchstone.py:17` 硬编码了 `D:\Desktop\sts2mod\CombatSolver`）。下面直接提供**零 Windows 依赖的 Mac 原生 Zsh/Bash 模板**。

### 2.4 远端 `/workspace/cs-bench/` 目录速查

| 远端路径 | 职责与注意事项 |
| --- | --- |
| `/workspace/cs-bench/portable_wave3b_clean_23109e6a/` | 只读模板（含 `sts2_data/`、`ritsu_compat/`、`ritsu_shared/`、`run_portable.sh`、`harness/`），仅用于 `cp -al` |
| `/workspace/cs-bench/repo_mirror_wave3b_clean_23109e6a/` | 只读源码/配置镜像模板（含 `.local/tool-build/OfflineSearchHarness/bin/Release/net9.0/`），仅用于 `cp -al` |
| `/workspace/cs-bench/corpora_touchstone/` | **39 场试金石**（`pbs0x` 24 场 + `m1x` 15 场，bundles 软链至 `corpora/`） |
| `/workspace/cs-bench/corpora/` | **219 场全量黄金集**（`pbs0x` 135 + `m1x` 49 + `corpora` 18 + `choices` 17） |
| `/workspace/cs-bench/scripts/run_suite.py` | 192 核 NUMA 绑核并发评测引擎（支持 `--workers`、`--dop`、`--suites`、`--budget-ms`） |
| `/workspace/cs-bench/slots/<slot>/` | 多分支并发隔离槽位（每槽 64 核带 `.band_locks/`；单人 Mac 跑实验也可用 `/workspace/cs-bench/task_<tag>/`） |

### 2.5 Mac 开箱即用命令模板（上传 + SHA-256 核验 + 39 场 / 219 场 / 远端门禁）

**Step A：上传并克隆隔离沙箱（严格校验 SHA-256）**
```bash
TAG="w6_exp1"
SSH_OPTS="-o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=3"
HOST="root@217.171.200.22"
MOD_DLL=".godot/mono/temp/bin/Release/CombatSolver.dll"
HARN_DLL=".local/tool-build/OfflineSearchHarness/bin/Release/net9.0/OfflineSearchHarness.dll"
MOD_SHA=$(shasum -a 256 "$MOD_DLL" | awk '{print $1}')
HARN_SHA=$(shasum -a 256 "$HARN_DLL" | awk '{print $1}')
echo "Local SHA: mod=${MOD_SHA:0:12} harness=${HARN_SHA:0:12}"

tar -czf "/tmp/${TAG}_dlls.tar.gz" -C "$(dirname "$MOD_DLL")" CombatSolver.dll -C "$(dirname "$HARN_DLL")" OfflineSearchHarness.dll

ssh $SSH_OPTS -p 37590 "$HOST" "set -euo pipefail
  P=/workspace/cs-bench/portable_${TAG}; M=/workspace/cs-bench/repo_mirror_${TAG}; O=/workspace/cs-bench/task_${TAG}
  MB=\$M/.local/tool-build/OfflineSearchHarness/bin/Release/net9.0
  rm -rf \$P \$M \$O
  cp -al /workspace/cs-bench/portable_wave3b_clean_23109e6a \$P
  cp -al /workspace/cs-bench/repo_mirror_wave3b_clean_23109e6a \$M
  rm -f \$P/harness/CombatSolver.dll \$P/harness/OfflineSearchHarness.dll \$MB/CombatSolver.dll \$MB/OfflineSearchHarness.dll
  mkdir -p \$O"

scp $SSH_OPTS -P 37590 "/tmp/${TAG}_dlls.tar.gz" "${HOST}:/workspace/cs-bench/task_${TAG}/dlls.tar.gz"
rm -f "/tmp/${TAG}_dlls.tar.gz"

ssh $SSH_OPTS -p 37590 "$HOST" "set -euo pipefail
  P=/workspace/cs-bench/portable_${TAG}; M=/workspace/cs-bench/repo_mirror_${TAG}; O=/workspace/cs-bench/task_${TAG}
  MB=\$M/.local/tool-build/OfflineSearchHarness/bin/Release/net9.0
  tar -xzf \$O/dlls.tar.gz -C \$P/harness/ && rm -f \$O/dlls.tar.gz
  cp -f \$P/harness/CombatSolver.dll \$MB/CombatSolver.dll
  cp -f \$P/harness/OfflineSearchHarness.dll \$MB/OfflineSearchHarness.dll
  sha256sum \$P/harness/CombatSolver.dll \$P/harness/OfflineSearchHarness.dll \$MB/CombatSolver.dll \$MB/OfflineSearchHarness.dll"
```

**Step B：后台启动 39 场试金石（~35–55s）或 219 场全量（~3–6min）**
```bash
# 39 场试金石：MODE=touchstone, WORKERS=16, CORPORA=/workspace/cs-bench/corpora_touchstone, SUITES=pbs0x,m1x
# 219 场全量：  MODE=full219,    WORKERS=24, CORPORA=/workspace/cs-bench/corpora,            SUITES=corpora,choices,m1x,pbs0x
CORPORA="/workspace/cs-bench/corpora_touchstone"
SUITES="pbs0x,m1x"
WORKERS=16

ssh $SSH_OPTS -p 37590 "$HOST" "set -euo pipefail
  O=/workspace/cs-bench/task_${TAG}
  cat > \$O/launch.sh << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
export DOTNET_gcServer=0 DOTNET_PROCESSOR_COUNT=4 TMPDIR=/dev/shm/cs-bench-${TAG}
trap 'rc=\$?; echo \$rc > /workspace/cs-bench/task_${TAG}/exit_code.txt; rm -rf \"\$TMPDIR\"' EXIT
mkdir -p \"\$TMPDIR\"; ulimit -n 65536 || true
/venv/main/bin/python /workspace/cs-bench/scripts/run_suite.py \
  --tag ${TAG} \
  --portable-dir /workspace/cs-bench/portable_${TAG} \
  --repo-mirror /workspace/cs-bench/repo_mirror_${TAG} \
  --corpora-dir ${CORPORA} --out-dir /workspace/cs-bench/task_${TAG} \
  --suites ${SUITES} --workers ${WORKERS} --dop 4 \
  --profile Medium --budget-ms 15000 --potion-policy Smart --search-mode Coordinator
EOF
  chmod +x \$O/launch.sh
  nohup setsid \$O/launch.sh </dev/null >\$O/nohup.log 2>&1 & echo PID=\$!"
```

**Step C：独立 SSH 查进度与拉回结果（可直接在远端对比基线或拉回本地）**
```bash
ssh $SSH_OPTS -p 37590 "$HOST" "O=/workspace/cs-bench/task_${TAG}; [ -f \$O/exit_code.txt ] && echo DONE:\$(cat \$O/exit_code.txt) || tail -n 5 \$O/nohup.log"
# 完成后打包拉回：
ssh $SSH_OPTS -p 37590 "$HOST" "tar -czf /workspace/cs-bench/task_${TAG}.tar.gz -C /workspace/cs-bench/task_${TAG} ."
mkdir -p ".local/runs/${TAG}"
scp $SSH_OPTS -P 37590 "${HOST}:/workspace/cs-bench/task_${TAG}.tar.gz" ".local/runs/${TAG}/${TAG}.tar.gz"
tar -xzf ".local/runs/${TAG}/${TAG}.tar.gz" -C ".local/runs/${TAG}"
```

**Step D：远端全门禁命令模板（`--check-hot-layout` / `DOP=8` / `strategy-policies`）**
```bash
# 1) 毫秒级布局与合成契约单测（含 0 B 分配断言）
ssh $SSH_OPTS -p 37590 "$HOST" "DOTNET_gcServer=0 DOTNET_PROCESSOR_COUNT=4 /workspace/cs-bench/portable_${TAG}/run_portable.sh --check-hot-layout"

# 2) DOP=1 == DOP=8 全门禁（Gate A/B1/B2/C, 核验 0.0 B/step 与前缀单调）
ssh $SSH_OPTS -p 37590 "$HOST" "DOTNET_gcServer=0 DOTNET_PROCESSOR_COUNT=8 /workspace/cs-bench/portable_${TAG}/run_portable.sh --verify-hot-parity --dop 8"

# 3) 策略与药水口径回归（31/31 PASS）
ssh $SSH_OPTS -p 37590 "$HOST" "DOTNET_gcServer=0 DOTNET_PROCESSOR_COUNT=4 /workspace/cs-bench/portable_${TAG}/run_portable.sh --verify-strategy-policies"
```

---

## 3. 最后 10 场 `0.x` 同起点落后局精确逐局作战图

> **数据口径**：最终 `cV` 与差距取自 `effb082a` 219 场终验 `wave45_final_219`（`ready_stamp_matched=True`），节点/耗时与明细参照同版本试金石 `wave45_w5_ts`；Stage 0 X 光淘汰数据取自 `stage0_prefix_xray.md`（基线 `23109e6a`，标注 `Obs` 为玩家真实操作段、`Prj` 为后续同起点胜线推演段）；`ΔV = solver_cV − player_cV`（负值表示落后人类；`PB-083` 为全场唯一 0.x 同起点战败）。

| # | Case ID (Split) | 角色 / 关卡 | `effb082a` 终验现状 (`W/L`, `cV`, 耗时/节点) | 人类 `cV` (`损/药`) & `ΔV` | Stage 0 X 光精确死因（回合/步/段 + 门禁） | 人类妙手核心摘要 | Wave 6 推荐突破方向 |
|---:|---|---|---|---|---|---|---|
| 1 | **`PB-120`** *(holdout)* | Silent / Skulking Colony (E) | `W 26h/1p T8` **`-35.00`** (`15.0s`, 1.61M) *(较基线 `-39` 已追 +4V!)* | `-34.00` (`25h/1p`) **`-1.00`** | `T4#0 DEFEND` (`13/34 Obs`) · `1st T2#0 SigCap → MidTurnBeamScoreEvicted` (`Δ=-131.5k`)；**S4 `m07..09` 全死 `MidTurnPotionBucketStarved@T3#1`** | T1 `BACKFLIP` 调窗保 0 伤对接 T3 舵轮 → **憋 `POTION_OF_BINDING` 至 T4** 敌人叠力后交药 → T5 `SURVIVOR` 精准弃 `BECKON` 省 1 费免 6 穿甲 | **P0 极易补刀（仅差 1 HP）**：Suffix LNS 开启 Wave 5 Retention + T2/T3 延迟交药多锚点 |
| 2 | **`PB-071`** *(dev)* | Necrobinder / Aeonglass (B) | `W` **`-1.80`** (`15.0s`, **53.9k**) *(终验 `-1.80`，试金石波动 `10h/0p -2.0`)* | `-1.20` (`9h/0p`) **`-0.60`** | `T1#4 EndTurn[TYRANNY→ENFEEBLING]` (`5/40 Prj`) · **`BoundaryShortlistSigCapEvicted(2/2)`** (`glob #155/5063, Δ=+1.10M, Inv=29/115`) + **15s 仅跑 3 成员** | T1 `TYRANNY` 精准选耗 `ENFEEBLING_TOUCH` 控牌堆相位；**Wave 5 R2 已实证双层 SigCap 直接翻盘至 `-0.40 Beat`！** | **P0/P1 立竿见影**：压缩/吞吐减负释放 Stage 2 瓶颈，或允许早期轻量双层 SigCap 触达 T1 边界 |
| 3 | **`PB-009`** *(dev)* | Defect / Scrolls of Biting (M) | `W 13h/0p T2` **`-15.00`** (`15.0s`, 826k) | `-11.00` (`2h/1p`) **`-4.00`** | `T3#0 STRIKE` (`11/31 Prj`, Obs `1/1`) · **`MidTurnBeamScoreEvicted`** (`bkt1 rk=2105/2718, Δ=-2.25M, Surv=45/35, sig=3/3`) | **T1 零出牌直接 `EndTurn` 触发 `PAELS_EYE`** 免吃 `PAPER_CUTS` 永久削血 → T2 `CANDELABRA` 5 费 `REBOOT` 滤诅咒 + 喝 `POWER_POTION(BULK_UP)` | **P2 精准外科**：X 光已证 T1 活过、死在 **T3#0**！需跨 T2–T3 继承 `ExtraTurn` 血统保活席位 + 对齐 `PaperCuts` 永久 MaxHP 扣分 |
| 4 | **`PB-052`** *(dev)* | Ironclad / Decimillipede (E) | `W 50h/2p T7` **`-67.00`** (`15.0s`, 702k) | `-63.00` (`46h/2p`) **`-4.00`** | `T1#4 STRIKE+1→tgt=1` (`5/28 Prj`) · **`MidTurnSigCapEvicted(3/3)`** (`Δ=+134.0k, Inv=4/89, Opt=4/76`) | **T1 先喝 `CLARITY` 抽 `STRIKE` + `FYSH_OIL` 再打 `ARMAMENTS+1`** 升级全手牌把 `STAMPEDE` 降 1 费并立刻拍下；求解器把 `CLARITY` 拖到 0 费末尾喝 | **P0/P2**：回合内「先抽牌/抽牌药 → 全手牌升级修改器」防被晚喝药 `p=1` 分支挤死 + `Suffix LNS` 开启 Wave 5 `EnemyDistSig` |
| 5 | **`PB-104`** *(dev)* | Silent / Knowledge Demon (B) | `W 0h/1p T6` **`-9.00`** (`15.0s`, 531k) | `-1.40` (`4h/0p`) **`-7.60`** | `T2#1 HIDDEN_DAGGERS[DEF,DEF]` (`6/66 Obs`) · **`MidTurnBeamScoreEvicted`** (`Δ=-1.19M`) + **5/10 成员 `MidTurnParetoDominated`** | T1 0 伤留牌回合**主动打 `PIERCING_WAIL` 消耗腾 1 手牌位**防 T2 爆 10 手牌漏抽 `HIDDEN_DAGGERS` → T2 起手 `ASSASSINATE` 易伤 157 爆发（0 药） | **P2 高杠杆**：`HotEvaluator` 加通用「留牌手牌上限溢出惩罚」+ 放宽 `DominatesCandidate` 留牌空位支配 + `Suffix LNS` 零药双层 SigCap |
| 6 | **`PB-051`** *(holdout)* | Ironclad / Decimillipede (E) | `W 27h/0p T8` **`-21.00`** (`15.0s`, 573k) *(较基线 `-25` 已追 +4V!)* | `-12.00` (`18h/0p`) **`-9.00`** | MAP-Elites **9/10 全死 `T2#2 FEED` `MidTurnSigCapEvicted(3/3)`**（S4 Bal **全局 `#7/4466, Δ=+399.5k`**！） | T1 `SHOCKWAVE→STOKE+1` 后选 **`COLOSSUS+1`**（非 `UNMOVABLE+1`）减半易伤入伤 → T2 `FEEL_NO_PAIN→TAUNT→FEED` → **T5 零出牌 `PAELS_EYE` 跳回合** | **P0/P2**：Wave 5 `EnemyDistSig` 接入 `Suffix LNS`（T1/T2 重根）+ 后期回合 `ExtraTurn` 保活席位 |
| 7 | **`PB-085`** *(dev)* | Regent / Queen (B) | `W 15h/2p T13` **`-47.00`** (`15.0s`, **205k**) | `-27.00` (`9h/1p`) **`-20.00`** | `T4#0 ORBIT+1` (`23/80 Obs`) · `1st T1#3 → MidTurnBeamScoreEvicted` (`Δ=-205.8k`)；`m03 S2` 触发 `MidTurnPotionBucketStarved` + 15s 吞吐受限 | T1–T2 已与求解器高度对齐（单喝 `OROBIC_ACID` + `GUARDS+1` 转锁链牌），**核心是 T3 忍住不喝第 2 瓶 `TOUCH_OF_INSANITY`**；180s+1GiB 已翻盘 `7h/1p (-25)` | **P0/P1**：压缩/TT 吞吐减负释放 15s 预算 + **T2 末 `noExtraPaid` Suffix LNS**（从对齐的 T2 末 100% 束宽搜不喝第 2 药线） |
| 8 | **`PB-097`** *(dev)* | Silent / Aeonglass (B) | `W 52h/1p T16` **`-61.00`** (`15.0s`, 736k) | `-38.00` (`29h/1p`) **`-23.00`** | `T2#1 PIERCING_WAIL` (`8/66 Obs`) · **`MidTurnSigCapEvicted(3/3)`**（**glob `#59/8193`, 与第一名完全同分 `-4,270,540`!**） | T2 喝 `STABLE_SERUM` **连跨两回合捏死 `NIGHTMARE+1` 不打** → **T4 故意裸吃 27 血复制 3 张 `WRAITH_FORM+1`** → T5–T16 连续 12 回合无形 0 伤 | **P3 深局攻坚**：`BoardInvestment` 纳入留牌/复制潜力 + 长局 Boss 仅在 Stage 4 `Setup`/Suffix 内自适应拉长 Rollout 视野（6→10–12T）+ T2 Suffix LNS 开 Wave 5 SigCap |
| 9 | **`PB-091`** *(dev)* | Regent / Mecha Knight (E) | `W 48h/2p T8` **`-75.00`** (`15.0s`, **300k**) | `-44.00` (`35h/1p`) **`-31.00`** | `T2#1 GLOW+1` (`7/45 Obs`, 紧接 `WISH→GLOW`) · **`MidTurnSigCapEvicted(3/3)`** (`Δ=+137.0k, Opt=43/48`)；**`WISH→GLOW` 未被 `ChoiceProbe` 剪掉！** | T1 先 `COSMIC_INDIFFERENCE` 不污染牌顶（已对齐！）→ **T2 `WISH` 搜 `GLOW+1`** + `FALLING_STAR` 破双人工对齐 T4 `DECISIONS(BULWARK×3)` → T5 仅交 9 血 `BLOCK_POTION` | **P0/P1**：吞吐减负让 15s 触达 **T1 末 Suffix LNS + Wave 5 SigCap**（Wave 5 R2 已证 `+16V` 至 `-59`），同时 Bucket 1 保护低价药（9 HP vs 18 HP） |
| 10 | **`PB-083`** *(dev)* | Regent / Knowledge Demon (B) | **`LOSS 0h/0p T3`** (`eHP=349`, `15.0s`, **215k**, `TimeLimit`) | `-15.65` (`19h/1p`) **`LOSS`** | `T2#2 EndTurn(T2)` (`7/77 Obs`) · **`BoundaryShortlistSigCapEvicted(2/2)`**（**7/7 全员死于同一点**，`Δ=+902.0k, Inv=7/48`） | T2 拒 `DISINTEGRATION` 选 `MIND_ROT` 上 `SPECTRUM_SHIFT` → T3 卖 13 血触发 `CENTENNIAL_PUZZLE` → T5 拒 `SLOTH` 上 `FEEL_NO_PAIN+ENTROPY` → **T7 交 `SPEED_POTION`** → T9 `VOID_FORM` T12 胜 | **P1+P3 头号硬骨头（唯一 0.x 败局）**：① 消除 138 次压缩清 TT 雪崩让 15s 突破 T3；② T2 边界启用双层 `SigCap` 救下 `SPECTRUM_SHIFT`；③ 无压早回合保 `bkt0` 延迟单药线 + 修正 `SLOTH` vs `DISINTEGRATION` 估值倒挂 |

> **一句话分布**：最后 10 场里，**4 场差距 `≤ 4V`**（`PB-071 -0.60`, `PB-120 -1.00`, `PB-009 -4.00`, `PB-052 -4.00`），**2 场中等差距**（`PB-104 -7.60`, `PB-051 -9.00`），**4 场重型 Boss/储君/静默终极战**（`PB-085 -20.00`, `PB-097 -23.00`, `PB-091 -31.00`, 唯一败局 `PB-083`）；其中 **4 场**（`PB-071/083/085/091`）在 15s 内仅展 `54k–300k` 节点就被吞吐卡死在 Stage 2–4 前段，根本没来得及跑到已落地的 Wave 4D/5 增强通道！

---

## 4. `1.x` 剩余 11 场未胜局作战图

> **全景**：`1.x` 全量 49 场中，`23109e6a` 基线原有 14 场败局（其中 `M1X-15` 与 `M1X-31` 为同种子重复样本，已在 Wave 4A 双双翻胜；`M1X-24` 也在 Wave 4A 结构溢出专救下翻胜）。因此终验 `wave45_final_219` 剩余的 **11 场未胜局** 即是 **`1.x` 全量 49 场最后的全部 11 场未胜局**（且全部满足 `old_solver_won=False`、`player_won=False`）。

### 4.1 瀑布巨兽专项群（5 场 `WATERFALL_GIANT_BOSS`）

| Case ID (Split) | 角色 | `effb082a` 现状 (`start→end HP`, `eHP`, 损/药, `V`, `T`, 终止, 节点) | 根因诊断与 Wave 6 突破口 |
|---|---|---|---|
| **`M1X-32`** *(ext)* | Silent | `66/70 → 56`, `eHP=128`, `10h/0p`, `V=-3.50`, `T16`, `TimeLimit`, 942k | **最高把握翻胜！** 胜线为 T2 喝 `ENERGY_POTION` 拍 3 费 `MEMENTO_MORI+1` 抢在 T19 破壳 + `NEUTRALIZE+1` 虚弱抗 T20 爆（`endHP=5`）。**Wave 5 R2 已实证双层 SigCap + 分回合桶直接翻胜 `M1X-32` (`BeatPlayer`)**；当前因 `effb082a` 将未胜局 Wave 5 排在 W960 之后，15s 内未能早触达！ |
| **`M1X-38`** *(ext)* | Silent | `26/70 → 11`, **`eHP=0`**, `15h/1p`, `V=-14.25`, `T23`, `TimeLimit`, 1.10M | 已打穿至 **`eHP=0`（互爆未活）**！需检查 `SteamPhase==1` 破壳前 1 回合的虚弱/留防规划，以及提前 2–4 回合破壳压低 `SteamEruptionPower` 爆炸伤害 |
| **`M1X-45`** *(ext)* | Silent | `19/70 → 14`, **`eHP=0`**, `5h/0p`, `V=-1.75`, **`T41`**, **`TurnLimit`**, 603k | 19 残血进战仍拖到 **T41 撞 `TurnLimit` 且 `eHP=0`**！一阶段消极叠甲拖太久令蒸汽叠爆且撞回合上限，需早回合抢破壳竞速 + 核查 `SteamPhase==1` 抗爆 |
| **`M1X-35`** *(ext)* | Ironclad | `55/80 → 23`, `eHP=55`, `32h/0p`, `V=-11.20`, `T20`, `TimeLimit`, 1.26M | 仅剩 `eHP=55`（已极接近破壳），15s 内跑了 1.26M 节点仍停在 `SteamPhase==0` 拖延线，需在 `!CleanWin()` 专属竞速成员中对 `SteamPhase==0` 施加递增时钟压力 |
| **`M1X-16`** *(top16)* | Fool | `41/77 → 41`, `eHP=161`, `0h/0p`, `V=0.00`, `T8`, `TimeLimit`, 1.08M | `top16` 核心高优先级；15s 仅推到 T8（Fool 箭/形态高分支），需吞吐减负 + `SteamPhase==0` 竞速引导 + 早触达双层 SigCap（Wave 5 R4 曾单靠留存将其推进 `+13.65V`） |

### 4.2 其余 6 场独立未胜局

| Case ID (Split) | 角色 / 关卡 | `effb082a` 现状 (`start→end HP`, `eHP`, 损/药, `V`, `T`, 终止, 节点) | 诊断与建议优先级 |
|---|---|---|---|
| **`M1X-33`** *(ext)* | Fool / Test Subject (B) | `87/87 → 87`, **`eHP=66`**, `0h/0p`, `V=0.00`, `T2`, `TimeLimit`, 992k | **极近翻胜**：满血、T2 已压到 `eHP=66` 但被 Fool 超高分叉拖满 15s，优先靠吞吐/结构去重提速推进至 T4+ |
| **`M1X-46`** *(ext)* | Fool / Phrog Parasite (E) | `61/77 → 61`, **`eHP=51`**, `0h/0p`, `V=0.00`, `T3`, `TimeLimit`, 1.25M | 同上：`eHP=51` 距本体击杀一步之遥，1.25M 节点卡死在 T3，属吞吐 + 早期去重问题 |
| **`M1X-27`** *(ext)* | Ironclad / Lagavulin Matriarch (B) | `40/94 → 0`, `eHP=115`, `40h/0p`, `V=-14.00`, `T10`, **`bnd=None`**, 1.11M | 11 场中唯一非 `TimeLimit`/`TurnLimit` 阵亡局（实打实死于 T10），需检查是否缺早回合用药或进攻开局线 |
| **`M1X-28`** *(ext)* | Regent / Aeonglass (B) | **`11/71`** `→ 11`, `eHP=504`, `0h/1p`, `V=-0.50`, `T2`, `TimeLimit`, **160k** | 11 血极危起手 + 储君高频选牌，15s 仅展 160k 节点停在 T2（与 `PB-071`/`PB-083` 同源的压缩/选牌吞吐墙） |
| **`M1X-34`** *(ext)* | Fool / Knowledge Demon (B) | `63/77 → 24`, `eHP=300`, `39h/0p`, `V=-13.65`, `T15`, `TimeLimit`, 280k | 15 回合长战 Boss + 高选牌分支；Wave 4C 非手牌双 Pilot 曾提分 `+10.85V` |
| **`M1X-29`** *(ext)* | Fool / Queen (B) | `59/75 → 59`, `eHP=517`, `0h/0p`, `V=0.00`, `T4`, `TimeLimit`, 457k | **注意 `ready=False, cs=False`（非同起点）**，优先级最低，仅作防退化观察 |

---

## 5. 已证伪 / 已放弃路线避坑清单（严禁重复踩坑！）

| # | 被证伪/放弃的改动 | 实测破坏证据 | 绝对禁令 / 正确替代 |
|---:|---|---|---|
| 1 | **Stage 1–3 全局压死 `DiscardPile` 克隆**（`maxClones 2/3 → 1`）或 **把有序 `Hand/Discard` / `Rng` / `CardUid` 塞进全局签名**（Wave 4A exp2 / Full 3B） | 剪掉洗牌后第 2 世界线，直接打伤 `PB-097`/`PB-021`/`M1X-39`（三者胜线分别来自 Stage 2 `Setup` 与 Stage 4 `W480/W640`）；有序指纹更制造 `k!` 排列克隆雪崩，连 600s 都打丢 `PB-086` 胜局 | `DeckStructSig` 保持**顺序无关多重集**、绝不碰 `CardUid`/`Rng`，绝不把基线 Stage 1–3 克隆上限压到 1 |
| 2 | **全局替换 Stage 1–3 或基线 `W640` 为 Wave 5 增强留存 / 放宽 `maxFine=3, maxCoarse=7/4`**（Wave 5 R1/R2/R3） | R1 致 `PB-052` 丢胜、`PB-075` 吞吐腰斩；R2 虽翻盘 `PB-071`/`M1X-32` 却重创 5 哨兵（`PB-075 -111`, `PB-021 -73`, `PB-097 -73`, `M1X-39 -86`, `M1X-22 -34.45`）；R3 放宽上限致 `PB-021 W→L` | **严守 Stage 1–3 + 基线 `W640` 100% 零扰动**；新留存策略走**增量追加成员**或**受控 Suffix LNS**，并用 `maxFine=2` 紧上限 |
| 3 | **`SelectEarlySetupFirstChoiceSeats` 从 Pilot A 抢席且放开 `DiscardPile`/`GeneratedCard`**（Wave 4C `31268f37`） | 挤压 Fool 选牌主力槽，导致哨兵 `PB-021` 从 `33h/2p (-42)` 暴跌至 `81h/2p (-177)` | 若重做 `WISH` 选牌前瞻，仅允许针对 `HotChoiceKind.DrawPile` 且 `cap >= 12` 的高扇出检索做**纯增量席位**，严禁从 Pilot A 扣槽 |
| 4 | **将 Wave 4C Rollout Core（`31268f37` 的 `Sly`/`Nightmare`/`Prolong`/`OffenseRace`）直接叠到 `effb082a`**（`wave45_w5_4c_ts`） | 实测 **0 新增胜场**（`M1X-39` 未动仍 `-6.10`），反伤 4 个 `1.x` 败局（`M1X-29/33/45/46`，如 `M1X-33` `0h/+0.00 → 63h/1p/-13.10`）→ 已干净回退至 `effb082a` | 勿盲目重挑 `31268f37`；瀑布巨兽竞速应通过**独立 `!CleanWin()` 专属成员**隔离，避免改变常规成员 Rollout 序 |
| 5 | **全成员强制开局保路 / 从 Bucket 2 抽 1/3 席位给粗网格**（`opening-180s`）或 **Stage 1–3 无门控谱系哈希**（Wave 4B v1） | 抽干 `PB-086` 的 Bucket 2 致 180s 胜局退回 T3 死；Stage 1–3 无门控哈希拖慢吞吐 10–15% 伤 `PB-097`/`PB-021` | 开局多样性必须作为 Stage 4 **独立后置成员**且热路径 0 开销门控 |
| 6 | **单靠 T1 `ExtraTurn` 微席位救 `PB-009`** | Stage 0 X 光证实 `PB-009` 在 Stage 2–4 已活过 T1 和 T2，真正死在 **`T3#0 STRIKE`**（`Δ=-2.25M`） | 必须做 **T2–T3 跨回合 `ExtraTurn` 血统保活**，而非只保 T1 边界 |
| 7 | **单线程惰性冷缓存哈希**（Wave 4A exp2 消融） | 实测比 4 线程 L1 热缓存并行计算反而慢 **`-25% ~ -35%`** | 结构签名/哈希保持在 `HotParallelExpander` 展开热缓存内按成员标志并行计算 |
| 8 | **Suffix LNS 允许晋升未胜 ongoing 轨迹**（Wave 4D 初版） | 导致 `PB-021` 败局被 ongoing 烧药轨迹覆盖 | 永久保留 `suffixPass.HasVictory` + `TryVerifyJoinedRouteFromRoot` T0 全程重放硬门禁 |
| 9 | **强追 10 场 `ready=False` 非同起点局，或误把 `PB-038` 当回归** | `0.x` 全量 135 场里有 37 场 `ready=False`（其中 9–10 场 Behind：`PB-015/017/021/022/023/024/027/034` [8 FOOL] + `PB-054` [铁甲]，`PB-043` 已在本轮翻盘 Beat）起手状态与玩家不一致；而 `PB-038` 是 `ready=True` 且已 **`BeatPlayer`**（`-55.55` vs `-68.3`），其 `vs 1.0.6` 仅因 Wave 3A 龙涎香重定价 `32→58`（战损反而 `12→0 HP`） | **唯一北极星指标：`0.x` 98 场 `ready_stamp_matched=True` 同起点冲 98/98**；`PB-021` 等仅作防退化哨兵，不强追人类分数 |

---

## 6. Mac 过夜冲刺 Wave 6 优先级路线图（按 ROI 排序）

### Track P0（最高 ROI，预计 1–2 小时拿下 3–5 场）：`HotSuffixLns` 增强（内嵌 Wave 5 Retention + T2/多锚点扩展）
- **切入点**：`src/HotSearch/HotSearchCoordinator.cs:923` 当前在 `RunSuffixJob` 内硬编码 `retention.EnableEnhancedSigAndBuckets = false;`！且 Phase 1 仅扫描 `bestTrace` 的 T1/T2 与 1 条 `secondaryTrace` 的 T1。
- **动作**：
  1. 允许 `RunSuffixJob` 传入 `bool enableEnhancedRetention`，在 `primary-T1`/`primary-T2` 与 `noExtraPaid` 后缀作业（或紧接的 Wave 5 增强后缀轮）中开启 **Two-Level `EnemyDistSig`/`DeckStructSig` + Turn-Aware Floor+Merit**；
  2. 将 `secondaryTrace` 扩展至可保 T2 不同开局锚点，并在 `Phase 1` 为长战/高损局追加 **T2 末 / T3 末** 无额外付费药精修作业（配合 `HotSuffixLns` 零退化仅胜线+T0 重放门禁，天然 **0 掉胜、0 伤哨兵**）；
  3. **直接命中**：`PB-120`（差 1 HP，T4 延迟交药）、`PB-051`（T2 `FEEL_NO_PAIN` 撞 `EnemyDistSig`）、`PB-052`（T1/T2 多敌撞车）、`PB-085`（T2 末 `noExtraPaid` 憋住第 2 药，180s 已证 `-25 Beat`）、`PB-091`（T1 已对齐，T2 集中束宽搜 `WISH→GLOW+1`）。

### Track P1（高杠杆基建，解锁 4 场卡吞吐 0.x + `M1X-32/16/28/33/46`）：压缩减负（Wave 4E Light）+ 未胜局早触达 Wave 5
- **切入点**：`PB-071`（54k 节点卡 Stage 2）、`PB-083`（215k 卡 T3）、`PB-085`（205k）、`PB-091`（300k）与 `M1X-28`（160k）全在 15s 撞上压缩/选牌吞吐墙；同时 `M1X-32` 在 `effb082a` 上因未胜局把 `RunWave5Enhanced()` 排在 W960 之后，15s 内来不及触发（而 Wave 5 R2 已实证它能直接翻胜 `M1X-32` 与 `PB-071`！）。
- **动作**：
  1. **回合内 `nextTurnCandidates` 有界修剪 + 跨压缩保留轻量 128-bit TT**：消除 `PB-083`/`PB-085`/`PB-091`/`PB-071` 每局 15–138 次压缩清空 TT 的算力雪崩，把 15s 吞吐提速 1.5–2.5×，让它们在 15s 内自然进入 Wave 4D/5；
  2. **未胜局 (`!CleanWin()`) 提前插入轻量 Wave 5 探测成员**（例如在 `4A structuralDedup` 专救之后、W960 之前插入 `Balanced W320 (MaxExpandedNodes=160_000, enableEnhancedRetention: true)`）——对已胜局零开销，直接给 `M1X-32`/`M1X-16`/`PB-083` 打开 15s 内的双层 `SigCap` 通道。

### Track P2（精准定点拿下 `PB-009` / `PB-104` / `PB-052`）：结构性机制补齐
- **`PB-009` (`-4V`) — `ExtraTurn` T2–T3 跨回合血统保护**：在 `HotSearchNode`（利用现有 flag 位，0 新增字节）透传 `TookExtraTurnInLineage`，在 T2–T3 回合内与边界保留 2–4 个独立保活席位，并在早期估值中对齐 `PaperCuts` 永久 MaxHP 损失扣分。
- **`PB-104` (`-7.6V`) — 留牌手牌上限溢出感知 + `DominatesCandidate` 放宽**：在 `HotEvaluator` 中对 `RetainHand` 状态下 `RetainedHandCount + NextTurnDraw > MaxHandSize` 施加通用溢出负权（自动激励 T1 腾槽，无特判），并在 `HotBeamRetention.DominatesCandidate` 中禁止高留牌溢出状态支配低溢出状态（解决 5/10 成员 `MidTurnParetoDominated`）。
- **`PB-052` (`-4V`) — 回合内「先抽牌 → 全局手牌升级」保护**：对含手牌修改器（如升级/降费全手牌）的回合内中间层，避免提前喝抽牌药被后置喝药分支在 `depth=1..4` 按药水即时扣分挤出。

### Track P3（终极 Boss 收官：`PB-083` 唯一 0.x 败局、`PB-097` & 5 瀑布巨兽）：长局价值 + 延迟用药 + 瀑布竞速孤立成员
- **`PB-083`（唯一 0.x 败局）& `PB-097` (`-23V`)**：
  1. 在 Wave 5 分回合药水桶基础上，对 **0 入伤/无压早回合** 提高 `bkt0` 留存（保护 T7 `SPEED_POTION` 延迟单药线）；
  2. 在 `HotEvaluator` `BoardInvestment` 中纳入通用的「跨回合留牌/待复制高 Setup 牌」价值，并校准 `CurseOfKnowledge`（`SLOTH` 限牌 vs `DISINTEGRATION`）在多牌引擎下的相对罚分；
  3. 仅在 **Stage 4 独立后置成员 / Suffix LNS**（绝不在 Stage 2 全局开启！）针对高剩余 `EnemyHp` Boss 战启用 `10–12` 回合长视野 Rollout，穿透 `PB-097` T4 卖 27 血换 T11–T16 无形的 6 回合视界墙。
- **瀑布巨兽 5 场 (`M1X-32/16/35/38/45`)**：
  - 优先核查 `M1X-38` (`eHP=0, T23`) 与 `M1X-45` (`eHP=0, T41 TurnLimit`) 的互爆日志，验证在 `!CleanWin()` 专属 **孤立竞速成员**（绝不污染常规 `Balanced`/`Setup` 或 4 个曾回归的 Fool/Silent 成员）中启用 `SteamPhase==0` 递增时钟惩罚 + `SteamPhase==1` 虚弱/抗爆保护的效果。

### 严格过夜冲刺门禁纪律（每轮实验必守）
1. **零硬编码、零过拟合**：所有改进须为通用状态/搜索机制，严禁按具体卡名/怪名/Case ID 写死特判。
2. **零墙钟分支 + 确定性**：所有调度仅由节点/宽度/结果状态决定，严守 `15s/30s/60s/180s/600s` 前缀单调与 `DOP=1 == DOP=8`。
3. **热路径 0 分配**：`PruneLayer` 与 `EvaluateState(..., computeStructSigs: true)` 严格保持 `0 B` 分配，Gate C 保持 `0.0 B/step`。
4. **快筛铁律**：改码 → Mac 编译（0 错 0 警）→ Vast.ai `--check-hot-layout` + **39 场试金石（~45s）** → 核对 **7 大哨兵**（`PB-021`/`PB-075`/`PB-077`/`PB-038`/`PB-097`/`M1X-39`/`M1X-22`）及 **新翻盘胜局**（`PB-058`/`PB-086`/`M1X-15`/`M1X-24`）**0 掉胜、0 实质退化**；无效立即 `git checkout -- .` 放弃。
5. **合入 `main` 前终审**：通过 **`codex::gpt-6.2-sol (high)` Diff-First 外审** + Vast.ai 远端 `--verify-hot-parity --dop 8` + `--verify-strategy-policies` + **219 场全量黄金集**（`0 HardErr, 0 Replans, 0 W→L`）+ `python3 tools/inspection/verify-documentation.py`。

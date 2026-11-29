# 测试历史卷 39

## 1.0.6 Var0 精度导入修复、Wither 回合末扣血对齐与 12 张动态计算牌差值去重验证

基线：基于 `1.0.6` 源码（`rust/` 零改动，沿用预构建 `sts2_combat_rs.dll`，SHA256 `F41E527BEC45D6ED0898346105B090A6CD6FF66009DF1F23E62729264B0142AE`）与 Windows Release 构建（.NET 9 / STS2 `v0.114.0` / RitsuLib `0.6.16`）。

### 本轮 Windows 实测门禁（全部 PASS）

- **正式发布构建与安全门禁**：
  - `pwsh -NoProfile -File tools\build\build-local-stack.ps1 -ForPublication -SkipCopyMod`：C# **0 警告 0 错误**，`AssemblyVersion=1.0.6.0`（`3,352,576 B`），通过 `Assert-ReleaseConnectionMetadata` 与 `Assert-ReleaseSecurityInvariants`，落位未改动预构建 `rust-kernel/sts2_combat_rs.dll`（`6,365,696 B`）。
  - `dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -p:CopyModOnBuild=false`：**0 警告 0 错误**。
- **离线内核、实机导入与策略门禁（`OfflineSearchHarness`）**：
  - `--check-hot-layout`：**PASS**（7/7 项，56 ms，`FixedCore=1128 B`，`Total=17256 B`，2808/2808 字节翻转变异 100% 检出）。
  - `--audit-hot-coverage`：**PASS**（0 gaps，185/185 反射检查，3067 ms）。
  - `--verify-hot-import`：**PASS（5/5，6192 ms）**：`1/WitherCanonicalImportAndTurnEndDamage`、`2/WitherVariantScaleImportAndTurnEndDamage`、`3/WitherNextFakeUpgradeAdvancesTo15WithoutDoubleCount`、`4/WitherT11AndT12FixedActionHpAndBlock`、`5/CrescentSpearCalculatedAttackVar0NoDoubleCount`。
  - `--verify-strategy-policies`：**PASS（5/5 suites，31/31 checks）**（Suite A 11/11、Suite B 6/6、Suite C 6/6、Suite D 2/2、Suite E 6/6）。
  - `--verify-hot-parity --dop 8`：**PASS（0 failures）**：
    - Gate A：19/19 PASS；
    - Gate B1：全 6 角色（含愚者）246 步 Pack/Unpack + 重放零差异；
    - Gate B2：`DOP=1 == DOP=8` 在 `dev-00` 与 `dev-01`（Evaluate / Coordinator）逐字段一致；
    - Gate C：50,000 次 `Unpack+PlayCard+Pack+Hash` 用时 `39.38 ms`（`0.79 us/step`，`1,269,741 trans/s`，`0.0 B/step`）。
- **静态边界、独立单元、工具、覆盖率与文档门禁**：
  - `pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1`：**PASS**（`hot_kernel_files=42 hot_search_files=11 search_dto_files=17`）。
  - `python -B tools\testing\run-independent-checks.py`：**6/6 PASS**。
  - `python -B tools\inspection\verify-tools.py`：**PASS**（`files=194 projects=16 errors=0`）。
  - `python -B tools\inspection\verify-coverage.py`：**PASS**（`data=618 fixtures=566 groups=38 errors=0`）。
  - `python -B tools\inspection\verify-documentation.py`：**PASS（0 errors）**。

### 未验证范围

- 发版期间 `SlayTheSpire2.exe` 正在运行，严格遵守不强杀游戏进程且不写入 `D:\Steam\...` 规则，本轮未向本地游戏目录部署，也未在可见 Steam 会话中执行实机运行；夸克网盘因未提供 session 凭据按预期跳过。

---
name: release-gate
description: Prepare CombatSolver releases, synchronize versions and player-safe changelogs, build publication ZIPs, and publish via Steam Workshop, GitHub Release, and Quark when requested.
---

# Release Workflow & Gate

严格区分 **准备发版** 与 **正式发版** 两个阶段，只在用户明确发出对应指令时执行相应阶段，并严格遵循用户当次对渠道的保留或跳过指示。

## 1. 指令边界

| 用户指令 | 执行范围 | 关键禁忌 |
| --- | --- | --- |
| 日常修改 / 修复 | 改码与验证 | **不**改版本号、**不**打标签、**不**推远端、**不**上传渠道 |
| **准备发版** | 版本号同步 + 文档与归档更新 + 全门禁验证 + 组装 `releases/CombatSolver-<ver>.zip` + 提交 `main` | **不**创建版本标签、**不** push 远端、**不**上传 Steam / GitHub / 夸克 |
| **发版** | 确认主干提交与最小 ZIP 就绪 + 打注释标签 `v<ver>` + 预检并多渠道发布 | 若用户声明跳过某渠道（如“不推夸克网盘”），严格跳过该渠道 |

## 2. 准备发版检查表

### 2.1 同步版本号（仅此 2 处）

- `CombatSolver.csproj`（`<Version>`）
- `CombatSolver.json`（`"version"`；若游戏最低版本或 RitsuLib 最低版本变化，同步更新 `"min_game_version"` 与 `dependencies`）

### 2.2 更新日志与文档归档（真实仓库路径）

- 新增 `docs/releases/<ver>-RELEASE_NOTES.md`（中英双语玩家说明）并登记至 [docs/releases/README.md](../../../docs/releases/README.md)：
  - **单源一致**：`docs/releases/<ver>-RELEASE_NOTES.md` 作为唯一内容来源，与 Steam 创意工坊更新日志（`workshop.json` 的 `changeNote`）等发布渠道共用同一套内容，不另写工坊精简版；跨渠道仅按需要转换排版格式（如 Markdown 转纯文本或 Steam BBCode），内容保持一致、不另做删减或重写。
  - **玩家视角与边界**：更新日志从玩家视角撰写，不汇报内部实现细节；游戏版本适配类更新仅概括说明已同步对应版本及涉及范围，不逐条复述官方补丁日志已列出的卡牌/数值/机制细则。
- 更新 [docs/DEVELOPMENT_NOTES.md](../../../docs/DEVELOPMENT_NOTES.md) 与 [docs/TEST_MATRIX.md](../../../docs/TEST_MATRIX.md)，将已定稿批次归档至 `docs/archive/development/` 与 `docs/archive/testing/`（同步更新各自 `README.md` 索引），确保两份主文均保持在 **200 行以内**；
- 若功能说明或版本依赖有变化，同步更新 [README.md](../../../README.md) 与 `docs/workshop/{metadata.json,schinese.txt,english.txt}`。

> **红线 ①：玩家可见更新日志严禁暴露内部开发与基准术语**
> 面向玩家的全部文案（`docs/releases/<ver>-RELEASE_NOTES.md`、GitHub Release 说明、Steam `workshop.json` `changeNote`、夸克网盘更新日志）**严禁出现内部开发或评测术语**：包括但不限于 `Wave`（如 Wave 3B/4A/4D/5/6）、`PB-xxx`、`M1X-xx`、`DOP`、`Holdout`、`SigCap`、`LNS`、`TT`、`IntroSort`、`HotKernel`、`Codex`、commit hash、内部脚本名或集群核数。
> 必须全部转化为玩家可感知的实际收益（更低战损、更快收尾、界面交互改善、具体卡牌/药水/选牌修复）。正面写法范例见 [1.0.7-RELEASE_NOTES.md](../../../docs/releases/1.0.7-RELEASE_NOTES.md) 与 [1.0.8-RELEASE_NOTES.md](../../../docs/releases/1.0.8-RELEASE_NOTES.md)。

### 2.3 发版前验证门禁

1. **发布构建与连接安全校验**（需要 `.local/presence.props`；`-SkipCopyMod` 可避免在游戏运行时写入游戏目录）：
   ```powershell
   pwsh -NoProfile -File tools\build\build-local-stack.ps1 -ForPublication -SkipCopyMod
   dotnet build tools\search\OfflineSearchHarness\OfflineSearchHarness.csproj -c Release -m:2
   ```
   （脚本内置 `Assert-ReleaseConnectionMetadata` 核验 Release DLL 的连接端点与证书固定元数据。）
2. **本地静态与独立检查**：
   ```powershell
   OfflineSearchHarness.exe --check-hot-layout
   pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1
   python -B tools\inspection\verify-tools.py
   python -B tools\inspection\verify-documentation.py
   python -B tools\testing\run-independent-checks.py
   ```
3. **内核/搜索/策略改动终验（Vast.ai 192 核分片，严禁 `1w`）**：
   ```powershell
   python tools/search/vast_runner.py full219 --workers 24 --dop 4 --slot rel
   python tools/search/vast_runner.py gates-dop8 --slot rel
   python tools/search/vast_runner.py soak --fights 200 --seed 4026 --pool high-risk --profile Medium --workers 32 --dop 4 --slot rel
   ```

### 2.4 组装最小发布 ZIP 与提交 `main`

- 注意：`tools\build\build-local-stack.ps1 -ForPublication` **只执行发布编译与元数据安全检查，不自动打 ZIP**。
- 从 `.godot\mono\temp\bin\Release\` 与仓库根目录组装最小发布包至 **`releases\CombatSolver-<ver>.zip`**，仅包含：
  1. `CombatSolver.dll`（已内嵌 `src/UI/English.json` 英文资源）
  2. `CombatSolver.json`（`"has_pck": false`，Mod 无 `.pck` 文件）
  3. `LICENSE`
  4. `THIRD_PARTY_NOTICES.md`
- 如需同步本地游戏目录，先检查 `SlayTheSpire2.exe` 未占用目标 DLL（绝不强杀游戏进程）。
- 确认 `git status --short` 无意外脏文件或遗留临时目录后，提交 `main`（如 `release: prepare v<ver>`）。

## 3. 正式发版流程

1. **前置确认与打注释标签**：
   确认当前位于 `main`、已跟踪文件干净、`releases\CombatSolver-<ver>.zip` 与 `HEAD` 一致，然后打注释标签：
   ```powershell
   git tag -a "v<ver>" -m "CombatSolver <ver>"
   ```
2. **统一发布脚本预检（`-ValidateOnly`）**：
   正式推送前先跑预检，核验 `main` 分支、标签提交一致、最小 ZIP、Release DLL 连接元数据、`workshop.json` `changeNote` 版本号与全部依赖路径：
   ```powershell
   pwsh -NoProfile -File tools\release\publish-release.ps1 -Version "<ver>" -QuarkSessionInput "<input>" -QuarkSessionId "<id>" -ValidateOnly
   ```
3. **Steam 创意工坊上传（`ModUploader.exe` + `WorkshopMetadata`）**：
   - **单源同步与 BBCode 格式**：`workshop.json` 的 `changeNote` 直接由 `docs/releases/<ver>-RELEASE_NOTES.md` 转换排版格式，不另写精简版、不删减或重写内容；**必须严格使用 Steam BBCode**（`[h1]`、`[h2]`、`[list]`、`[*]`、`[b]`、`[url]`），**严禁出现原始 Markdown 语法**（如 `#`、`**`、`- ` 列表或 `[text](url)`），且遵守上方第 2.2 节的更新日志规范与红线 ①。
   - > **红线 ②：Steam 同内容重传不会刷新或新增 Change Note**
     > Steam 创意工坊在 `content/` 文件内容无变化时重复执行 `ModUploader.exe upload -w`，**不会刷新或新增页面上的变更说明**！此外，`tools/release/WorkshopMetadata` 调用 `SubmitItemUpdate(handle, null)` 只改标题与简介，**不会写入或修复 Change Note**。
     > 因此**必须**在首次上传前即写准纯净中英双语 BBCode `workshop.json` `changeNote`，并确保 `content/` 已更新为新版 4 文件产生真实版本/字节变化后再一次传准；上传完成后务必实查创意工坊「变更说明」页核验已生效。
   - **保留预览图**：确认工作区 `previews/` 与既有截图一致（`01-cn1.jpg`–`04-en3.jpg`），不覆盖丢失媒体资源。
   - **双语标题/简介维护**：若修改了工坊标题或长简介，另行调用 `tools/release/WorkshopMetadata`（见 [tools/release/WorkshopMetadata/README.md](../../../tools/release/WorkshopMetadata/README.md) 与 [docs/workshop/README.md](../../../docs/workshop/README.md)）成对提交 `schinese` 与 `english`。
4. **GitHub 推送与 Release**：
   ```powershell
   git -c http.sslBackend=schannel push origin main "refs/tags/v<ver>"
   gh release create "v<ver>" "releases\CombatSolver-<ver>.zip" --verify-tag --title "CombatSolver <ver>" --notes-file "docs\releases\<ver>-RELEASE_NOTES.md"
   ```
5. **全渠道发布脚本与夸克网盘**：
   - 未要求跳过渠道时，可直接执行 `tools/release/publish-release.ps1` 按断点状态（`releases\CombatSolver-<ver>.publish-state.json`）顺序完成创意工坊、GitHub 与夸克网盘；
   - 夸克网盘版本由 `tools/release/quark-release-bundle.ps1` 自动基于最小 ZIP 写入 `QUARK_UPLOAD_PADDING.bin` 填充至超过 `15 MiB`（产物 `releases\CombatSolver-<ver>-Quark.zip`），脚本会自动将「最新版」中的旧包移入「老版本」并同步更新日志至「更新日志」；
   - 若用户明确跳过某渠道（如“不推夸克网盘”），只跑其余渠道并在收尾汇报中明确说明已按指示跳过。

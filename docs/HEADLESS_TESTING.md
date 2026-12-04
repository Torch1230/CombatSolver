# Headless 实例与并行测试

没有玩家问题包时，可用 [通用场景生成](GENERATED_COMBAT_SCENARIOS.md)：A10 初始装备加随机或指定牌/遗物/药水、精英/Boss，支持解析后配置重跑及批量证据。

> **可见游戏运行期红线**：当本机正在运行可见的 `SlayTheSpire2.exe` 窗口时，**严禁调用任何无头游戏测试或矩阵**（主机准入也会阻止未登记的可见游戏，且避免抢占玩家本机 CPU/内存）。日常机制校验、问题包复现与批量搜索回归一律优先走 [离线搜索宿主](OFFLINE_SEARCH_HARNESS.md)（单包 `--dop 2`）或经 `tools/search/vast_runner.py` 提交至 Vast.ai 192 核集群（`16–40w × dop 4`，禁 `1w`）。

这是测试基础设施，不是单场搜索多核优化，也不支持多可见游戏窗口。游戏内请求仍串行，由各进程的 `ProtocolHost` 处理；不同实例才能并行。

只想批量量搜索指标（宽度、预算、保留规则的对照）或跑纯 .NET 语义复现而不需要 Godot 界面断言时，优先使用 [离线搜索宿主](OFFLINE_SEARCH_HARNESS.md) 与 `python -B tools/testing/run-independent-checks.py`：前者不启动 Godot，后者不依赖游戏目录即可完成独立单元测试。涉及真实 Godot 场景生命周期、UI 排版交互或 Mod 加载接线时，再走本文无头流程。

## 用法

固定小预算搜索使用 `-FixedSearchBudget -SearchBudgetOverrideMilliseconds 1500`，Bash 对应 `--fixed-search-budget --search-budget-override-milliseconds 1500`。需要在不改玩家设置的情况下覆盖多策略路线搜索时，使用 `-UseNoveltyPortfolioForTest` / `--use-novelty-portfolio-for-test`；该开关只存在于无人测试协议，结束请求时由 `ProtocolHost` 重置。生产只有一套搜索配置；旧 `ForceShortSearchOnly` 和短/深预算输入仅作为兼容入口，不能据此断言阶段。旧 `ExpectedInitialSearchPhase`/`DeepSearchTriggered`/`DeepSearchImprovedResult` 参数已删除，改断言总工作量、边界和实际路线。新回放政策覆盖文件使用 `profile` / `fixedBudget`；旧归档的 `deepProfile` 仍可读取。

先在各任务自己的 worktree 构建，禁止两个 agent 同时构建同一 worktree（本机游玩期编译统一带 `-m:2`）：

```sh
dotnet build CombatSolver.csproj -c Release -m:2 -p:CopyModOnBuild=false
```

Linux 示例（各终端/agent 运行自己的请求）：

```sh
bash tools/testing/run-unattended-test.sh --headless-instance semantic-a --headless-execution-mode parallel --headless-memory-reservation-mib 4096 --headless-cpu-reservation 2 --timeout-seconds 120 --exit-on-complete
bash tools/testing/run-unattended-test.sh --headless-instance semantic-b --headless-execution-mode parallel --headless-memory-reservation-mib 4096 --headless-cpu-reservation 2 --timeout-seconds 120 --exit-on-complete
```

macOS 有一个最小入口 `tools/testing/run-unattended-test-macos.sh`（`<请求 JSON> [超时秒]`）：APFS 克隆游戏包到 `.local/headless-mac/`，`Contents/MacOS/mods` 只放本 worktree 构建的 CombatSolver 与工坊里的 RitsuLib，用隔离 `HOME` 承载 `user://`，直接写入 `coverage/**/*.json` 同形的请求。它没有排队、复用、资源预约与矩阵；全新 profile 第一次启动只生成 `settings.save`（游戏会因“没看过模组警告”跳过所有模组），第二次起才真正跑请求。

Windows 使用 PowerShell 7.4 或更新版本，参数对应 `-HeadlessInstance`、`-HeadlessExecutionMode Parallel`、`-HeadlessMemoryReservationMiB`、`-HeadlessCpuReservation`、`-HeadlessQueueTimeoutSeconds`；场景参数与已有原生启动器相同。

Windows 与 Linux 首次初始化隔离配置时优先复制玩家的 `default` 目录；没有该目录时，将唯一包含 `settings.save` 的 Steam 账号配置复制到私有 `default/1`。没有可用配置或有多个 Steam 账号配置时明确失败，不猜测测试账号。静音、启用 Mod 和测试状态写入仅作用于私有副本，后续请求复用该副本。Windows 配置选择的独立验证入口为 `pwsh -File tools/testing/test-headless-profile.ps1`，不启动游戏。

Coding agent 运行无头游戏测试时必须加 `-CleanupInstanceOnExit`，Bash 对应 `--cleanup-instance-on-exit`。它会强制请求在完成后退出，并在成功、失败、取消或超时的收束路径释放租约和实例锁，再删除完整私有实例。仅停止进程的 `ExitOnComplete` 不删除实例目录。批量复用只允许发生在同一批次内部，批次最后一次请求必须带清理开关。

实例 ID 默认由 worktree 路径生成，也可显式指定（64 字符内的字母、数字、点、下划线、短横线）。默认实例根是当前仓库 `.local/headless-instances/<实例>`，完整游戏/Mod 快照不会写入 `%LOCALAPPDATA%`、XDG state 或其他用户目录；只有显式设置 `COMBATSOLVER_HEADLESS_ROOT` 才改变这个精确实例目录。同实例第二个 producer 立即拒绝，不能替换已有请求。每个实例拥有私有游戏可执行文件及 Mod 栈、APPDATA/LOCALAPPDATA 或 XDG 数据/配置/缓存、日志和协议文件。不会往源游戏目录安装临时 RitsuLib，也不会覆盖玩家存档。

默认 DLL 来自本 worktree 的 Release 产物、manifest 来自仓库根 `CombatSolver.json`；`--combat-solver-build-dir` / `-CombatSolverBuildDir` 可以指定包含 DLL 和 manifest 的冻结构建目录（Windows 无头启动器还需要对应构建的 `CombatSolver.MemoryCleaner.exe`）。其他游戏文件和 Mod 从指定源游戏复制，RitsuLib 从指定依赖路径复制；完整内容身份参与复用判断。构建、依赖或源游戏变化时，只停本实例精确认领的旧游戏，再发布新快照。Linux 优先 reflink；旧游戏快照移动到实例内 retired 目录，保留可回收证据，不自动删除用户目录。

RitsuLib 多版本包的预检查与依赖加载器一致：从 manifest 选择不高于游戏版本的最新 API 目标。例如当前游戏 `0.114.0` 会选择包内的 `0.114.0`（或不高于它的最新兼容目标）。没有可用目标或选中模块缺失时仍拒绝启动；实际程序集由 RitsuLib 加载器验证。

## 排队、复用与资源

- 默认 `exclusive`：等待其他已登记实例退出；`parallel` 显式启用，当前最多同时两个游戏。队列超时默认 120 秒，与实际场景的超时分开。
- 每用户主机共享协调目录：Linux `${XDG_STATE_HOME:-$HOME/.local/state}/CombatSolver/headless-host-v1`，Windows `%LOCALAPPDATA%/CombatSolver/headless-host-v1`。所有工作任务必须使用同一协调目录；不要按任务改这个路径。`COMBATSOLVER_HEADLESS_HOST_ROOT` 只供无游戏测试隔离，绕开它会失去跨任务互斥。
- CPU 默认预约 2（单核机为 1），内存默认预约 4096 MiB；累计 CPU 不超主机逻辑 CPU，内存预留至少 2 GiB 主机余量，同时考虑当前可用内存及其他尚未兑现预约。预约只是准入记账，不是 OS 硬配额，也不自动降低搜索 DOP；应按峰值内存与原生开销选择预约，4 GiB 不保证容纳所有场景。
- Passed 不代表进程可复用；仍需匹配本请求的静稳 Ready ACK。小批次可以复用同一进程，最后一项必须请求 `ExitOnComplete`，否则暖进程仍占名额并阻塞独占队列。Held 继续占名额且不能复用；发布本实例 release 文件后只退出本实例。
- 取消、Failed、超时只清理本实例精确 PID/出生身份。PID 复用、无法读取身份、损坏或孤儿 lease 必须封闭失败/保留，不能按进程名杀掉其他任务。
- 未登记游戏（包括旧版启动器与可见游戏）会阻止新请求准入，两个模式都一样。主机锁不能约束不使用它的第三方启动器；做性能测试前仍需协调其他任务，不能声称它是系统级排他锁。

`COMBATSOLVER_HEADLESS_ROOT` 仍可指定精确实例目录，迁移前遗留的活进程/不兼容 marker 不会冒险接管。并行结果只作正确性和总测试吞吐证据，不用于单场速度、暂停或峰值内存 A/B；最终可见端性能结论仍来自正常可见 Steam 的独占测试。

## 矩阵与停止实例

`tools/testing/run-headless-matrix.sh` / `tools/testing/run-headless-matrix.ps1` 接受相同的实例、执行模式、资源预约和冻结构建参数，并传给每个场景。矩阵锁覆盖场景间隙；不同实例可以并行，同实例的第二个矩阵立即拒绝。结果文件也应为每个矩阵单独指定。

仅停止本实例时使用 `--stop-instance` / `-StopInstance`，并传入原来的实例 ID 和 `COMBATSOLVER_HEADLESS_ROOT`（若曾指定）。它在实例 producer 锁内验证归属及 PID/出生身份；不会构建快照、检查构建产物、排队申请游戏名额、发布场景请求或启动游戏。已退出实例可幂等清理，未知身份或无 marker 的存活私有游戏保留并报错。矩阵的预清理、失败和尾部清理也调用此模式，不再通过一个额外游戏场景请求退出。

## 验证边界

`bash tools/testing/test-headless-runtime.sh` 使用原生子进程替身验证租约、排队与隔离，不启动游戏；`--snapshots` 单独验证产物隔离，`--snapshot-failures` 单独注入哈希/复制/发布失败。Windows helper 自测为 `pwsh -File tools/testing/test-headless-runtime.ps1`，`-ProfileOnly` 单独检查资料复制与重解析点拒绝。这些结果不等于真实双游戏、真实 Mod 加载或 Windows 进程生命周期通过；真实验收另记入 [TEST_MATRIX.md](TEST_MATRIX.md)。

两端 helper 自测同时验证完整实例清理：只有所有权标记匹配、租约不存在、私有游戏未运行且目录内没有重解析点/符号链接时才删除；归属不明时保留现场并失败。

Linux 暖进程准入只预约尚未兑现的增长量（预约减已用 RSS，最小为 0），与 Windows 口径一致；总预约、CPU 和主机余量限制仍生效。`bash tools/testing/test-headless-runtime.sh --warm-memory` 定向覆盖该边界和等待期间的租约替换。`HoldAfterInitialSearch` 与 `StopAfterInitialSolverResultAssertion` 互斥，两端入口在准入前拒绝同时使用；采样停在初次结果时使用 Hold 保持游戏存活。

`tools/testing/test-headless-matrix-runtime.sh` / `tools/testing/test-headless-matrix-runtime.ps1` 检查矩阵参数、暖进程尾部清理、拒绝外来身份和取消隔离；`--stop-only` / `-StopOnly` 另调用真实启动器入口，验证无构建产物时也不会为清理启动游戏。Linux 停止测试使用原生进程替身；Linux 上的 PowerShell 测试不代表 Windows 实机或原生 Ctrl+C 通过。

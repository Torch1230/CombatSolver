using System.Diagnostics;
using System.Globalization;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    internal async Task RunInCombatRustKernelContractAsync(
        CombatState combatState,
        Player player)
    {
        VerifyRustSettingsMigration();

        NGame host = NGame.Instance
            ?? throw new InvalidOperationException("战斗内 Rust 内核合同测试要求活动宿主 NGame。");
        if (!InCombatRustKernelBridge.HasInstalledBackendArtifact())
            throw new InvalidOperationException("战斗内 Rust 内核合同测试要求已安装 rust-kernel/ 本地库。");

        int startedTurn = player.PlayerCombatState?.TurnNumber
            ?? throw new InvalidOperationException("玩家缺少战斗状态。");

        int totalEnemyHp = combatState.Enemies.Where(static e => e.IsAlive).Sum(static e => e.CurrentHp);
        if (totalEnemyHp < 60)
        {
            foreach (Creature enemy in combatState.Enemies)
            {
                if (!enemy.IsAlive)
                    continue;
                int targetHp = Math.Max(80, enemy.MaxHp);
                await CreatureCmd.SetMaxHp(enemy, targetHp);
                await CreatureCmd.Heal(enemy, targetHp);
            }
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        }

        SolverSettingsData savedSettings = SolverSettings.Current;
        bool prevAutoTurn = _protocolHost.AutomaticTurnSearchEnabled;
        _protocolHost.SetAutomaticTurnSearchEnabledForTesting(false);
        try
        {
            SolverSettingsData contractSettings = savedSettings with
            {
                SolverDisabled = false,
                AutomaticCalculationEnabled = false,
                AutoEnableFullAuto = false,
                UseRustCombatKernel = true,
                SearchMaxDegreeOfParallelism = 4,
                PerformancePreset = SolverPerformancePreset.Custom,
                SearchBeamWidth = 24,
                SearchMaxExpandedNodes = 4_000,
                SearchMaxCardBranchesPerNode = 32,
                SearchMaxPileChoiceBranchesPerAction = 18,
                SearchMaxHandChoiceBranchesPerAction = 24,
                SearchTimeLimitSeconds = 15d,
            };
            SolverSettings.ApplyForTesting(contractSettings);

            // Probe corrupt-DLL fallback BEFORE the first valid native activation so this test
            // never requires unloading a library that owns persistent Rayon worker threads.
            SetStage("verify_in_combat_rust_kernel_corrupt_fallback");
            string corruptScratch = Path.Combine(
                Directory.GetCurrentDirectory(),
                ".local",
                "tool-tasks",
                "rust-kernel",
                "corrupt-" + Guid.NewGuid().ToString("N"));
            string? prevOverride = InCombatRustKernelBridge.ModDirectoryOverrideForTesting;
            try
            {
                Directory.CreateDirectory(Path.Combine(corruptScratch, "rust-kernel"));
                File.WriteAllText(
                    Path.Combine(corruptScratch, "rust-kernel", InCombatRustKernelBridge.NativeLibraryFileName),
                    "corrupt-native-binary-bytes");
                InCombatRustKernelBridge.ResetForTesting();
                InCombatRustKernelBridge.ModDirectoryOverrideForTesting = corruptScratch;
                SolverSettings.ApplyForTesting(contractSettings with { UseRustCombatKernel = true });

                long successBeforeCorrupt = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
                SolverController.RequestSearch(host, combatState, SearchReason.Manual);
                SolverResult corruptFallbackResult = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
                corruptFallbackResult.AssertCompleteTurnOutcomes();

                if (!InCombatRustKernelBridge.IsCorrupt)
                    throw new InvalidOperationException("损坏的 rust-kernel 本地库未标记为 IsCorrupt。");
                if (InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.HotKernel
                    || InCombatSolverBackendState.RustKernelSuccessCountForTesting != successBeforeCorrupt)
                {
                    throw new InvalidOperationException(
                        $"损坏 rust-kernel 后未回退到 HotKernel：last={InCombatSolverBackendState.LastUsedBackendForTesting}。");
                }
            }
            finally
            {
                InCombatRustKernelBridge.ModDirectoryOverrideForTesting = prevOverride;
                InCombatRustKernelBridge.ResetForTesting();
                if (Directory.Exists(corruptScratch))
                    Directory.Delete(corruptScratch, recursive: true);
            }

            SetStage("verify_in_combat_rust_kernel_turn1");
            long successBeforeTurn1 = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
            // The corrupt-DLL fallback already populated the C# cache for this root.
            SolverController.RequestSearch(host, combatState, SearchReason.Deploy);
            SolverResult turn1Result = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));

            if (turn1Result.StartTurnNumber != startedTurn || turn1Result.BestNode.Actions.Count == 0)
            {
                throw new InvalidOperationException(
                    $"第 {startedTurn} 回合 Rust 内核返回无效路线：turn={turn1Result.StartTurnNumber}, actions={turn1Result.BestNode.Actions.Count}。");
            }
            turn1Result.AssertCompleteTurnOutcomes();
            if (InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.RustKernel
                || InCombatSolverBackendState.RustKernelSuccessCountForTesting != successBeforeTurn1 + 1)
            {
                throw new InvalidOperationException(
                    $"第 {startedTurn} 回合未使用 RustKernel 后端：last={InCombatSolverBackendState.LastUsedBackendForTesting}, " +
                    $"exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}({InCombatSolverBackendState.LastExclusionDetailForTesting}), " +
                    $"fallback={InCombatSolverBackendState.LastFallbackCodeForTesting}({InCombatSolverBackendState.LastFallbackDetailForTesting})。");
            }
            int expectedMinDop = System.Environment.ProcessorCount >= 2 ? 2 : 1;
            int actualDop = InCombatSolverBackendState.LastEffectiveParallelismForTesting ?? 0;
            if (actualDop < expectedMinDop || actualDop > 4)
            {
                throw new InvalidOperationException(
                    $"第 {startedTurn} 回合 RustKernel 有效并行度超出预期：{actualDop}（期望 {expectedMinDop}..4）。");
            }
            SolverOverlay.RefreshControls();
            InCombatBackendDisplaySnapshot rustBackendDisplay =
                InCombatSolverBackendState.CaptureCachedDisplaySnapshot(SolverSettings.Current.UseRustCombatKernel);
            if (rustBackendDisplay.LastUsedBackend != InCombatBackendKind.RustKernel
                || rustBackendDisplay.EffectiveParallelism != actualDop)
            {
                throw new InvalidOperationException(
                    $"战斗内 Rust 内核遥测状态未记录 Rust：backend={rustBackendDisplay.LastUsedBackend}, dop={rustBackendDisplay.EffectiveParallelism}");
            }

            SetStage("verify_in_combat_rust_kernel_deploy_turn1");
            await SolverController.DeployResolvedTurnForTesting(host, combatState, turn1Result);
            await WaitForPlayableTurnAsync(host, combatState, player, startedTurn + 1, TimeSpan.FromSeconds(25));
            if (SolverController.UnexpectedReplanCountForTesting != 0)
            {
                throw new InvalidOperationException(
                    $"Turn 1 RustKernel 部署发生计划外重算：count={SolverController.UnexpectedReplanCountForTesting}。");
            }

            SetStage("verify_in_combat_rust_kernel_turn2_transplant");
            long successBeforeTurn2 = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
            SolverController.RequestSearch(host, combatState, SearchReason.Manual);
            SolverResult turn2Result = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
            if (turn2Result.StartTurnNumber != startedTurn + 1 || turn2Result.BestNode.Actions.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Turn 2 中途移植 RustKernel 返回无效路线：turn={turn2Result.StartTurnNumber}, actions={turn2Result.BestNode.Actions.Count}。");
            }
            turn2Result.AssertCompleteTurnOutcomes();
            if (InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.RustKernel
                || InCombatSolverBackendState.RustKernelSuccessCountForTesting != successBeforeTurn2 + 1)
            {
                throw new InvalidOperationException(
                    $"Turn 2 中途移植未使用 RustKernel 后端：last={InCombatSolverBackendState.LastUsedBackendForTesting}, " +
                    $"exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}({InCombatSolverBackendState.LastExclusionDetailForTesting}), " +
                    $"fallback={InCombatSolverBackendState.LastFallbackCodeForTesting}({InCombatSolverBackendState.LastFallbackDetailForTesting})。");
            }

            await VerifyRustFallbackBudgetAndCancellationAsync(host, combatState, contractSettings);

            SetStage("verify_in_combat_rust_kernel_disabled_fallback");
            long successBeforeDisabled = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
            SolverSettings.ApplyForTesting(contractSettings with { UseRustCombatKernel = false });
            SolverController.RequestSearch(host, combatState, SearchReason.Manual);
            SolverResult disabledFallbackResult = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
            disabledFallbackResult.AssertCompleteTurnOutcomes();
            if (InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.HotKernel
                || InCombatSolverBackendState.RustKernelSuccessCountForTesting != successBeforeDisabled)
            {
                throw new InvalidOperationException(
                    $"关闭 UseRustCombatKernel 后未回退到 HotKernel：last={InCombatSolverBackendState.LastUsedBackendForTesting}。");
            }
            SolverOverlay.RefreshControls();
            InCombatBackendDisplaySnapshot disabledBackendDisplay =
                InCombatSolverBackendState.CaptureCachedDisplaySnapshot(SolverSettings.Current.UseRustCombatKernel);
            if (disabledBackendDisplay.LastUsedBackend != InCombatBackendKind.HotKernel
                || disabledBackendDisplay.UseRustKernel)
            {
                throw new InvalidOperationException(
                    $"关闭 Rust 内核后遥测状态仍显示 Rust：backend={disabledBackendDisplay.LastUsedBackend}, useRust={disabledBackendDisplay.UseRustKernel}");
            }

            _completedChecks.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"InCombatRustKernelContract:Turn1Dop={actualDop}:Turn2Transplant=RustKernel:DisabledFallback={InCombatSolverBackendState.LastUsedBackendForTesting}:CorruptFallback=Verified:SettingsMigration=Verified:TimeoutFallbackBudget=Verified:UserCancellation=Verified"));
        }
        finally
        {
            SolverSettings.ApplyForTesting(savedSettings);
            _protocolHost.SetAutomaticTurnSearchEnabledForTesting(prevAutoTurn);
        }
    }

    private static void VerifyRustSettingsMigration()
    {
        SolverSettingsData fresh = new();
        if (fresh.UseRustCombatKernel
            || SolverSettings.ApplyCurrentPerformanceMigrationForTesting(fresh).UseRustCombatKernel)
            throw new InvalidOperationException("新设置应默认关闭 Rust 内核。");
        if (fresh.MaxCombatSolveSeconds != 300
            || SolverSettings.ApplyCurrentPerformanceMigrationForTesting(fresh).MaxCombatSolveSeconds != 300)
            throw new InvalidOperationException("新设置默认最大求解时长应为 300 秒。");

        SolverSettingsData legacy = SolverSettings.RoundTripForTesting(fresh with
        {
            PerformanceMigrationVersion = 248,
            UseRustCombatKernel = true,
            PerformancePreset = SolverPerformancePreset.Custom,
            MaxCombatSolveSeconds = 17,
            SearchTimeLimitSeconds = 14,
            SearchBeamWidth = 73,
            SearchMaxExpandedNodes = 80_000,
            SearchMaxDegreeOfParallelism = 3,
        });
        SolverSettingsData migrated = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy);
        if (migrated != (legacy with
            {
                PerformanceMigrationVersion = SolverSettings.CurrentPerformanceMigrationVersion,
                UseRustCombatKernel = false,
            }))
            throw new InvalidOperationException("248 应迁移到当前版本，关闭 Rust 并保留自定义时长与其他设置。");

        SolverSettingsData legacy249Default = SolverSettings.RoundTripForTesting(fresh with
        {
            PerformanceMigrationVersion = 249,
            UseRustCombatKernel = true,
            MaxCombatSolveSeconds = 30,
        });
        SolverSettingsData migrated249Default = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy249Default);
        if (migrated249Default != (legacy249Default with
            {
                PerformanceMigrationVersion = SolverSettings.CurrentPerformanceMigrationVersion,
                MaxCombatSolveSeconds = 300,
            }))
            throw new InvalidOperationException("249 默认 30 秒应升级到 300 秒，并保留玩家重新启用的 Rust 设置。");

        SolverSettingsData optedIn = SolverSettings.RoundTripForTesting(migrated with
        {
            UseRustCombatKernel = true,
            MaxCombatSolveSeconds = 30,
        });
        if (!optedIn.UseRustCombatKernel
            || optedIn.MaxCombatSolveSeconds != 30
            || SolverSettings.ApplyCurrentPerformanceMigrationForTesting(optedIn) != optedIn)
            throw new InvalidOperationException("当前迁移版本应保留玩家重新启用 Rust 与手动设置的 30 秒时长。");
    }

    private async Task VerifyRustFallbackBudgetAndCancellationAsync(
        NGame host, CombatState combatState, SolverSettingsData settings)
    {
        var previousRustHook = InCombatRustKernelBridge.RunInCombatHookForTesting;
        var previousHotHook = SolverController.BeforeHotKernelSearchForTesting;
        try
        {
            SetStage("verify_in_combat_rust_kernel_timeout_fallback");
            SolverSettings.ApplyForTesting(settings with { MaxCombatSolveSeconds = 1, SearchTimeLimitSeconds = 1 });
            SolverSettingsSnapshot expected = SolverSettings.Capture();
            int? expectedBudgetOverride = SearchBudgetOverrideMilliseconds;
            var hotPolicy = new TaskCompletionSource<SearchPolicySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            SolverController.BeforeHotKernelSearchForTesting = policy => hotPolicy.TrySetResult(policy);
            InCombatRustKernelBridge.RunInCombatHookForTesting = async (request, _, token) =>
            {
                await Task.Delay(Math.Min(request.SearchBudgetMilliseconds, 1_000), token);
                return new RustKernelResponseDto(
                    RustKernelAbi.Version, "TimedOut", null, null, null, null, null,
                    request.MaxDegreeOfParallelism, request.SearchBudgetMilliseconds);
            };

            SolverController.RequestSearch(host, combatState, SearchReason.Manual);
            SolverResult fallback = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
            fallback.AssertCompleteTurnOutcomes();
            if (InCombatSolverBackendState.LastFallbackCodeForTesting != "rust_kernel_timeout"
                || InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.HotKernel
                || !hotPolicy.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException("注入 Rust 超时后应进入 HotKernel 搜索。");

            SearchPolicySnapshot actual = await hotPolicy.Task;
            if (actual.BudgetOverrideMilliseconds != expectedBudgetOverride
                || actual.MaxCombatSolveSeconds != expected.MaxCombatSolveSeconds
                || actual.Profile != (CheckpointProfileOverride ?? expected.Profile)
                || actual.FixedBudget != FixedSearchBudget
                || actual.AdaptiveEscalationEnabled != expected.AdaptiveEscalationEnabled)
                throw new InvalidOperationException("Rust 超时回退后 HotKernel 应取得原始搜索预算。");

            SetStage("verify_in_combat_rust_kernel_user_cancellation");
            long fallbacksBeforeCancellation = InCombatSolverBackendState.RustKernelFallbackCountForTesting;
            var rustStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceledSearchFallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SolverController.BeforeHotKernelSearchForTesting = _ => canceledSearchFallback.TrySetResult();
            InCombatRustKernelBridge.RunInCombatHookForTesting = async (_, _, token) =>
            {
                rustStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("注入的 Rust 搜索应由取消令牌终止。");
            };

            SolverController.RequestSearch(host, combatState, SearchReason.Manual);
            Stopwatch wait = Stopwatch.StartNew();
            while (!rustStarted.Task.IsCompleted && SolverController.IsSearching && wait.Elapsed < TimeSpan.FromSeconds(5))
                await host.ToSignal(host.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
            if (!rustStarted.Task.IsCompleted)
                throw new InvalidOperationException("取消测试未进入 Rust 搜索。");

            SolverController.StopSearchByUser(host);
            wait.Restart();
            while (SolverController.IsSearching && wait.Elapsed < TimeSpan.FromSeconds(5))
                await host.ToSignal(host.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
            if (SolverController.IsSearching || canceledSearchFallback.Task.IsCompleted
                || SolverController.LastCompletedResultForTesting is not null
                || SolverController.LastSearchFailureForTesting is not null
                || InCombatSolverBackendState.ActiveBackendForTesting != InCombatBackendKind.None
                || InCombatSolverBackendState.RustKernelFallbackCountForTesting != fallbacksBeforeCancellation)
                throw new InvalidOperationException("用户停止 Rust 搜索后应直接取消。");
        }
        finally
        {
            if (SolverController.IsSearching)
                SolverController.CancelSearchForTesting();
            InCombatRustKernelBridge.RunInCombatHookForTesting = previousRustHook;
            SolverController.BeforeHotKernelSearchForTesting = previousHotHook;
        }
    }

    private static async Task<SolverResult> WaitForManualSearchResultAsync(NGame host, TimeSpan timeout)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (SolverController.LastSearchFailureForTesting is { } failure)
                throw new InvalidOperationException($"战斗内搜索失败：{failure}");
            if (!SolverController.IsSearching)
            {
                if (SolverController.LastCompletedResultForTesting is { } result)
                    return result;
                throw new InvalidOperationException(
                    $"战斗内搜索提前结束但未产生结果：exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}({InCombatSolverBackendState.LastExclusionDetailForTesting}), " +
                    $"fallback={InCombatSolverBackendState.LastFallbackCodeForTesting}({InCombatSolverBackendState.LastFallbackDetailForTesting})。");
            }
            await host.ToSignal(host.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
        }
        throw new TimeoutException(
            $"等待战斗内搜索完成超时（{timeout.TotalSeconds:0.#} 秒）：active={InCombatSolverBackendState.ActiveBackendForTesting}, " +
            $"last={InCombatSolverBackendState.LastUsedBackendForTesting}, " +
            $"exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}, " +
            $"fallback={InCombatSolverBackendState.LastFallbackCodeForTesting}({InCombatSolverBackendState.LastFallbackDetailForTesting})。");
    }

    private static async Task WaitForPlayableTurnAsync(
        NGame host,
        CombatState combatState,
        Player player,
        int expectedTurn,
        TimeSpan timeout)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (!CombatManager.Instance.IsInProgress || CombatManager.Instance.IsOverOrEnding)
                throw new InvalidOperationException($"等待第 {expectedTurn} 回合期间战斗提前结束。");
            if (ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), combatState)
                && combatState.CurrentSide == CombatSide.Player
                && player.PlayerCombatState?.Phase == MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play
                && player.PlayerCombatState.TurnNumber == expectedTurn
                && !SolverController.IsDeploying
                && !CombatManager.Instance.PlayerActionsDisabled
                && !RunManager.Instance.ActionExecutor.IsRunning
                && RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompleted)
            {
                return;
            }
            await host.ToSignal(host.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
        }
        throw new TimeoutException($"等待玩家第 {expectedTurn} 回合可操作边界超时。");
    }
}

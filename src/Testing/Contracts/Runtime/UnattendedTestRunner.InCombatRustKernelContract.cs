using System.Diagnostics;
using System.Globalization;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    internal async Task RunInCombatRustKernelContractAsync(
        CombatState combatState,
        Player player)
    {
        VerifyRustSettingsMigration();

        NGame host = NGame.Instance
            ?? throw new InvalidOperationException("战斗内 Rust 禁用合同测试要求活动宿主 NGame。");
        int startedTurn = player.PlayerCombatState?.TurnNumber
            ?? throw new InvalidOperationException("玩家缺少战斗状态。");

        SolverSettingsData savedSettings = SolverSettings.Current;
        bool prevAutoTurn = _protocolHost.AutomaticTurnSearchEnabled;
        var prevRustHook = InCombatRustKernelBridge.RunInCombatHookForTesting;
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
            if (SolverSettings.IsRustCombatKernelEnabled
                || contractSettings.UseRustCombatKernel
                || SolverSettings.Current.UseRustCombatKernel
                || SolverSettings.Capture().UseRustCombatKernel)
            {
                throw new InvalidOperationException("禁用玩家入口期间 UseRustCombatKernel 必须恒为 false。");
            }

            RustKernelEligibilityResult eligibility = InCombatRustKernelEligibility.AssessHostAndCombat(
                combatState,
                SolverSettings.Capture());
            if (eligibility.IsEligible || !string.Equals(eligibility.FailureCode, "user_disabled", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"禁用玩家入口期间准入评估应返回 user_disabled：eligible={eligibility.IsEligible}, code={eligibility.FailureCode}。");
            }

            SetStage("verify_in_combat_rust_kernel_forced_disabled");
            long successBefore = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
            InCombatRustKernelBridge.RunInCombatHookForTesting = (_, _, _) =>
                throw new InvalidOperationException("禁用玩家入口期间禁止调用 Rust 战斗内核桥接。");

            SolverController.RequestSearch(host, combatState, SearchReason.Manual);
            SolverResult hotResult = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
            if (hotResult.StartTurnNumber != startedTurn || hotResult.BestNode.Actions.Count == 0)
            {
                throw new InvalidOperationException(
                    $"第 {startedTurn} 回合 HotKernel 返回无效路线：turn={hotResult.StartTurnNumber}, actions={hotResult.BestNode.Actions.Count}。");
            }
            hotResult.AssertCompleteTurnOutcomes();

            if (InCombatSolverBackendState.LastUsedBackendForTesting != InCombatBackendKind.HotKernel
                || InCombatSolverBackendState.RustKernelSuccessCountForTesting != successBefore
                || !string.Equals(InCombatSolverBackendState.LastExclusionCodeForTesting, "user_disabled", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"禁用玩家入口后未强制走 HotKernel：last={InCombatSolverBackendState.LastUsedBackendForTesting}, " +
                    $"exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}({InCombatSolverBackendState.LastExclusionDetailForTesting})。");
            }

            SolverOverlay.RefreshControls();
            InCombatBackendDisplaySnapshot disabledBackendDisplay =
                InCombatSolverBackendState.CaptureCachedDisplaySnapshot(SolverSettings.Current.UseRustCombatKernel);
            if (disabledBackendDisplay.LastUsedBackend != InCombatBackendKind.HotKernel
                || disabledBackendDisplay.UseRustKernel)
            {
                throw new InvalidOperationException(
                    $"禁用 Rust 入口后遥测状态异常：backend={disabledBackendDisplay.LastUsedBackend}, useRust={disabledBackendDisplay.UseRustKernel}。");
            }

            _completedChecks.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"InCombatRustKernelContract:DisabledEntry=Verified:Backend={InCombatSolverBackendState.LastUsedBackendForTesting}:Exclusion={InCombatSolverBackendState.LastExclusionCodeForTesting}:SettingsMigration=Verified"));
        }
        finally
        {
            if (SolverController.IsSearching)
                SolverController.CancelSearchForTesting();
            InCombatRustKernelBridge.RunInCombatHookForTesting = prevRustHook;
            SolverSettings.ApplyForTesting(savedSettings);
            _protocolHost.SetAutomaticTurnSearchEnabledForTesting(prevAutoTurn);
        }
    }

    private static void VerifyRustSettingsMigration()
    {
        SolverSettingsData fresh = new();
        if (fresh.UseRustCombatKernel
            || (fresh with { UseRustCombatKernel = true }).UseRustCombatKernel
            || SolverSettings.ApplyCurrentPerformanceMigrationForTesting(fresh).UseRustCombatKernel)
        {
            throw new InvalidOperationException("新设置与直接赋值均应强制关闭 Rust 内核。");
        }
        if (fresh.MaxCombatSolveSeconds != 300
            || SolverSettings.ApplyCurrentPerformanceMigrationForTesting(fresh).MaxCombatSolveSeconds != 300)
        {
            throw new InvalidOperationException("新设置默认最大求解时长应为 300 秒。");
        }

        SolverSettingsData legacy248 = SolverSettings.RoundTripForTesting(fresh with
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
        SolverSettingsData migrated248 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy248);
        if (migrated248 != (legacy248 with
            {
                PerformanceMigrationVersion = SolverSettings.CurrentPerformanceMigrationVersion,
                UseRustCombatKernel = false,
            })
            || migrated248.UseRustCombatKernel)
        {
            throw new InvalidOperationException("248 应迁移到当前版本，关闭 Rust 并保留自定义时长与其他设置。");
        }

        SolverSettingsData legacy249Default = SolverSettings.DeserializeForTesting(
            """{"performanceMigrationVersion":249,"useRustCombatKernel":true,"maxCombatSolveSeconds":30}""");
        SolverSettingsData migrated249Default = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy249Default);
        if (legacy249Default.UseRustCombatKernel
            || migrated249Default.UseRustCombatKernel
            || migrated249Default.PerformanceMigrationVersion != SolverSettings.CurrentPerformanceMigrationVersion
            || migrated249Default.MaxCombatSolveSeconds != 300)
        {
            throw new InvalidOperationException("249 默认 30 秒应升级到 300 秒，且强制关闭 Rust。");
        }

        SolverSettingsData legacy249Custom = SolverSettings.DeserializeForTesting(
            """{"performanceMigrationVersion":249,"useRustCombatKernel":true,"maxCombatSolveSeconds":60}""");
        SolverSettingsData migrated249Custom = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy249Custom);
        if (legacy249Custom.UseRustCombatKernel
            || migrated249Custom.UseRustCombatKernel
            || migrated249Custom.PerformanceMigrationVersion != SolverSettings.CurrentPerformanceMigrationVersion
            || migrated249Custom.MaxCombatSolveSeconds != 60)
        {
            throw new InvalidOperationException("249 自定义 60 秒应保留，且强制关闭 Rust。");
        }

        SolverSettingsData legacy250Explicit30 = SolverSettings.DeserializeForTesting(
            """{"performanceMigrationVersion":250,"useRustCombatKernel":true,"maxCombatSolveSeconds":30}""");
        SolverSettingsData migrated250Explicit30 = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(legacy250Explicit30);
        if (legacy250Explicit30.UseRustCombatKernel
            || migrated250Explicit30.UseRustCombatKernel
            || migrated250Explicit30.PerformanceMigrationVersion != SolverSettings.CurrentPerformanceMigrationVersion
            || migrated250Explicit30.MaxCombatSolveSeconds != 30)
        {
            throw new InvalidOperationException("250 手动 30 秒应完整保留，同时迁移至当前版本并强制关闭 Rust。");
        }

        SolverSettingsData manualCurrent = SolverSettings.DeserializeForTesting(
            $$"""{"performanceMigrationVersion":{{SolverSettings.CurrentPerformanceMigrationVersion}},"useRustCombatKernel":true,"maxCombatSolveSeconds":30}""");
        SolverSettingsData migratedCurrent = SolverSettings.ApplyCurrentPerformanceMigrationForTesting(manualCurrent);
        if (manualCurrent.UseRustCombatKernel
            || migratedCurrent.UseRustCombatKernel
            || migratedCurrent.MaxCombatSolveSeconds != 30
            || migratedCurrent != manualCurrent)
        {
            throw new InvalidOperationException("当前迁移版本手改 JSON 开启 Rust 时仍必须强制为 false，并保留自定义 30 秒时长。");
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
}

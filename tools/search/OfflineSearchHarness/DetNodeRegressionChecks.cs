using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;

namespace OfflineSearchHarness;

/// <summary>
/// Targeted fast unit checks for default-OFF <c>det_node_v1</c> contracts (P1-1 ~ P1-5):
/// fixed-identity <see cref="SolvedRouteCache"/> byte equality, zero-threshold stagnation guard,
/// watchdog separation, shared per-fight extension allowance, suffix-win anchor order,
/// and <see cref="HotSearchCoordinator.WidenAfter"/> mixed-cap / 4M ceiling / finite termination.
/// </summary>
internal static class DetNodeRegressionChecks
{
    public static int Run(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"--verify-det-node-v1 不接受额外参数：{string.Join(" ", args)}");
            return 2;
        }

        int passed = 0;
        RunCheck("1/SolvedRouteCacheFixedIdentityByteEquality", VerifyCacheKeyIdentity, ref passed);
        RunCheck("2/ExplicitEnableGatesAndZeroThresholdGuard", VerifyZeroThresholdGuard, ref passed);
        RunCheck("3/SuffixVerificationOrderAndFullPassAnchor", VerifySuffixAndFullPassAnchor, ref passed);
        RunCheck("4/WatchdogSeparationFromFixedBudget", VerifyWatchdogSeparation, ref passed);
        RunCheck("5/SharedPerFightExtensionAllowance", VerifySharedExtensionAllowance, ref passed);
        RunCheck("6/WidenAfterMixedCapUnifiedCeilingAndTermination", VerifyWidenAfterAndEarlyWidths, ref passed);
        RunCheck("7/MemoryStructSizes", VerifyMemoryStructSizes, ref passed);
        RunCheck("8/DefaultOffSerializedPayloadParity", VerifyDefaultOffSerializedPayloadParity, ref passed);

        Console.WriteLine($"ALL --verify-det-node-v1 CHECKS PASSED: {passed}/8");
        return 0;
    }

    private static void RunCheck(string name, Action body, ref int passed)
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static SearchPolicySnapshot CreateBasePolicy()
        => new(
            Profile: SolverSearchProfile.Default,
            PotionPolicy: SolverPotionPolicy.Smart,
            PotionStrategy: new PotionStrategySnapshot(SolverPotionPolicy.Smart, []),
            DetailedDiagnostics: false,
            VerifyIncrementalSearch: false,
            FixedBudget: true,
            MeasurePhasePerformance: false,
            MaxDegreeOfParallelism: 4,
            BudgetOverrideMilliseconds: 30_000,
            IncludeTurnSetup: false,
            TheftPolicy: null,
            ActTransitionBossHpStrategy: BossHpStrategy.ProgressionFirst,
            FinalBossHpStrategy: BossHpStrategy.ProgressionFirst,
            AcceptableBattleHpLoss: 0,
            Diagnostics: new SearchDiagnosticsSink(static _ => { }, static _ => { }));

    private static void VerifyCacheKeyIdentity()
    {
        Guid solverMvid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid gameMvid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        SearchPolicySnapshot defaultOff = CreateBasePolicy();

        byte[] offBytes = SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, defaultOff);
        string offJson = Encoding.UTF8.GetString(offBytes);
        string offHash = Convert.ToHexString(SHA256.HashData(offBytes));

        // Verify exact pre-change schema: zero Deterministic* / EnableDetNodeStagnation / portfolio override properties emitted when OFF.
        Check(!offJson.Contains("Deterministic", StringComparison.Ordinal),
            $"Default-OFF cache identity leaked Deterministic* property: {offJson}");
        Check(!offJson.Contains("EnableDetNodeStagnation", StringComparison.Ordinal),
            $"Default-OFF cache identity leaked EnableDetNodeStagnation property: {offJson}");
        Check(!offJson.Contains("EnableAnytimePortfolio", StringComparison.Ordinal),
            $"Default-OFF cache identity leaked EnableAnytimePortfolio property: {offJson}");
        Check(!offJson.Contains("PortfolioMaxTotalExpandedNodes", StringComparison.Ordinal),
            $"Default-OFF cache identity leaked PortfolioMaxTotalExpandedNodes property: {offJson}");
        using (JsonDocument doc = JsonDocument.Parse(offBytes))
        {
            string[] expectedTail =
            [
                "FixedBudget",
                "BudgetOverrideMilliseconds",
                "AdaptiveEscalationEnabled",
                "MaxCombatSolveSeconds",
                "Backend",
            ];
            string[] allProps = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToArray();
            Check(allProps.Length >= expectedTail.Length
                && allProps[^expectedTail.Length..].SequenceEqual(expectedTail, StringComparer.Ordinal),
                $"Unexpected default-OFF property tail: {string.Join(", ", allProps.TakeLast(10))}");
        }

        // Inert sub-fields populated while DeterministicNodeBudgetEnabled == false must be byte-identical to default-OFF.
        SearchPolicySnapshot offWithInertSubfields = defaultOff with
        {
            DeterministicNodeBudgetEnabled = false,
            EnableDetNodeStagnation = true,
            DeterministicWinStagnationPasses = 2,
            DeterministicWinStagnationNodes = 150_000,
            DeterministicHallwayEarlyStopMaxHpLoss = 4,
            DeterministicBaseTotalNodes = 500_000,
            DeterministicUnwonExtendTotalNodes = 2_000_000,
            DeterministicWidthCeilingOverride = 2_560,
            DeterministicUnwonMemberNodeCeiling = 4_000_000,
            DeterministicWidenUnwonOnHorizonStop = true,
            DeterministicSafetyWatchdogMilliseconds = 180_000,
            CaptureDeterministicBoundaryTrace = true,
            EnableAnytimePortfolio = false,
            PortfolioMaxTotalExpandedNodes = 123_456L,
        };
        byte[] inertBytes = SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, offWithInertSubfields);
        Check(offBytes.AsSpan().SequenceEqual(inertBytes),
            "Inert deterministic sub-fields altered cache identity while DeterministicNodeBudgetEnabled == false.");

        // Enabling det_node_v1 must produce a distinct SHA-256 cache key.
        SearchPolicySnapshot detOn = defaultOff with { DeterministicNodeBudgetEnabled = true };
        byte[] onBytes = SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, detOn);
        string onHash = Convert.ToHexString(SHA256.HashData(onBytes));
        Check(!string.Equals(offHash, onHash, StringComparison.Ordinal),
            "Enabling DeterministicNodeBudgetEnabled did not change SolvedRouteCache key.");

        // Pure diagnostic boundary trace must NOT alter cache key.
        byte[] traceOnBytes = SolvedRouteCache.SerializeFixedIdentityForTest(
            solverMvid, gameMvid, detOn with { CaptureDeterministicBoundaryTrace = true });
        Check(onBytes.AsSpan().SequenceEqual(traceOnBytes),
            "CaptureDeterministicBoundaryTrace altered cache identity.");

        // Every active route-affecting field must distinguish the cache key (including Nullable<int> = 0 vs null!).
        SearchPolicySnapshot[] variants =
        [
            detOn with { EnableDetNodeStagnation = true },
            detOn with { EnableDetNodeStagnation = true, DeterministicWinStagnationPasses = 2 },
            detOn with { EnableDetNodeStagnation = true, DeterministicPaidPotionStagnationPasses = 3 },
            detOn with { EnableDetNodeStagnation = true, DeterministicWinStagnationNodes = 150_000 },
            detOn with { EnableDetNodeStagnation = true, DeterministicPaidPotionStagnationNodes = 250_000 },
            detOn with { DeterministicMinNodesBeforeEarlyStop = 80_000 },
            detOn with { DeterministicHallwayEarlyStopMaxHpLoss = 0 },
            detOn with { DeterministicHallwayEarlyStopMaxHpLoss = 4 },
            detOn with { DeterministicBaseTotalNodes = 500_000 },
            detOn with { DeterministicBaseTotalNodes = 500_000, DeterministicUnwonExtendTotalNodes = 1_500_000 },
            detOn with { DeterministicWidthCeilingOverride = 2_560 },
            detOn with { DeterministicUnwonMemberNodeCeiling = 4_000_000 },
            detOn with { DeterministicWidenUnwonOnHorizonStop = true },
            detOn with { DeterministicSafetyWatchdogMilliseconds = 180_000 },
            detOn with { EnableAnytimePortfolio = false },
            detOn with { PortfolioMaxTotalExpandedNodes = 0L },
            detOn with { PortfolioMaxTotalExpandedNodes = 500_000L },
            detOn with { EnableAnytimePortfolio = false, PortfolioMaxTotalExpandedNodes = 500_000L },
        ];
        string onJson = Encoding.UTF8.GetString(onBytes);
        string portfolioOffJson = Encoding.UTF8.GetString(
            SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, detOn with { EnableAnytimePortfolio = false }));
        Check(onJson.Contains("\"EnableAnytimePortfolio\":true", StringComparison.Ordinal),
            "det_node_v1 cache identity missing EnableAnytimePortfolio:true.");
        Check(portfolioOffJson.Contains("\"EnableAnytimePortfolio\":false", StringComparison.Ordinal),
            "det_node_v1 cache identity missing EnableAnytimePortfolio:false.");
        HashSet<string> seen = new(StringComparer.Ordinal) { offHash, onHash };
        foreach (SearchPolicySnapshot variant in variants)
        {
            string h = Convert.ToHexString(SHA256.HashData(
                SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, variant)));
            Check(seen.Add(h), $"Duplicate cache hash detected for variant: {variant}");
        }
        Console.WriteLine($"  default_off_bytes={offBytes.Length} sha256={offHash[..16]}... det_on_sha256={onHash[..16]}... distinct_variants={seen.Count}");
    }

    private static void VerifyZeroThresholdGuard()
    {
        Stopwatch sw = Stopwatch.StartNew();

        // Explicit EnableDetNodeStagnation == false with positive thresholds must NEVER stop.
        HotSearchBudget disabledStag = new(
            sw, 1_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicStagnationEnabled: false,
            deterministicWinStagnationPasses: 1,
            deterministicWinStagnationNodes: 1);
        disabledStag.BeginDeterministicPass(true);
        disabledStag.SyncDeterministicCommittedParents(100);
        disabledStag.NotifyVictory();
        disabledStag.NotifySafeWinImprovement(usedPaidPotion: false);
        disabledStag.CompleteDeterministicFullPass(100, 1);
        disabledStag.CompleteDeterministicFullPass(100_000, 5);
        Check(!disabledStag.IsDeterministicStagnationActive, "Stagnation should be inactive when EnableDetNodeStagnation=false.");
        Check(disabledStag.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Disabled stagnation unexpectedly triggered stop.");

        // EnableDetNodeStagnation == true with (0, 0) thresholds must NEVER stop.
        HotSearchBudget zeroThresh = new(
            sw, 1_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicStagnationEnabled: true,
            deterministicWinStagnationPasses: 0,
            deterministicPaidPotionStagnationPasses: 0,
            deterministicWinStagnationNodes: 0,
            deterministicPaidPotionStagnationNodes: 0);
        zeroThresh.BeginDeterministicPass(true);
        zeroThresh.SyncDeterministicCommittedParents(100);
        zeroThresh.NotifyVictory();
        zeroThresh.NotifySafeWinImprovement(usedPaidPotion: false);
        zeroThresh.CompleteDeterministicFullPass(100, 1);
        zeroThresh.CompleteDeterministicFullPass(999_999, 10);
        Check(!zeroThresh.IsDeterministicStagnationActive, "Zero thresholds (0 && 0) must keep stagnation inactive.");
        Check(zeroThresh.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Zero thresholds (0 && 0) unexpectedly triggered stagnation.");

        // HasDynamicStopConditions must stay false in det_node_v1 and stay true in legacy Plan B mode.
        HotSearchBudget detActive = new(
            sw, 1_000, CancellationToken.None,
            maxExtendedBudgetMilliseconds: 5_000,
            winStagnationMilliseconds: 2_000,
            deterministicNodeMode: true,
            deterministicStagnationEnabled: true,
            deterministicWinStagnationPasses: 2,
            deterministicWinStagnationNodes: 100_000,
            deterministicBaseTotalNodes: 200_000,
            deterministicUnwonExtendTotalNodes: 400_000);
        Check(!detActive.HasDynamicStopConditions, "HasDynamicStopConditions must be false under det_node_v1.");

        HotSearchBudget legacyActive = new(
            sw, 1_000, CancellationToken.None,
            maxExtendedBudgetMilliseconds: 5_000,
            winStagnationMilliseconds: 2_000,
            deterministicNodeMode: false);
        Check(legacyActive.HasDynamicStopConditions, "Legacy Plan B HasDynamicStopConditions regressed.");
    }

    private static void VerifySuffixAndFullPassAnchor()
    {
        Stopwatch sw = Stopwatch.StartNew();
        HotSearchBudget budget = new(
            sw, 1_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicStagnationEnabled: true,
            deterministicWinStagnationPasses: 2,
            deterministicWinStagnationNodes: 500,
            deterministicMinNodesBeforeEarlyStop: 600);

        // Full pass 1 discovers safe win at 200 committed parents.
        budget.BeginDeterministicPass(isFullPass: true);
        budget.SyncDeterministicCommittedParents(200);
        budget.NotifyVictory();
        budget.NotifySafeWinImprovement(usedPaidPotion: false);
        budget.CompleteDeterministicFullPass(300, 1);
        Check(budget.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Should not stagnate immediately after discovering pass (passesSince=0).");

        // Full pass 2: passesSince=1 (<2), nodesSince=600 (>=500) -> no stop.
        budget.BeginDeterministicPass(isFullPass: true);
        budget.CompleteDeterministicFullPass(800, 2);
        Check(budget.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Should not stagnate with passesSince=1 < reqPasses=2.");

        // Suffix pass does NOT increment fullPassCount; verified root replay refreshes anchor at fullPass=2, nodes=900.
        budget.BeginDeterministicPass(isFullPass: false);
        budget.SyncDeterministicCommittedParents(900);
        Check(budget.EvaluateDeterministicBoundary(allowStagnation: false, allowExtendedFirstWin: false, out _) == DeterministicStopKind.None,
            "Suffix mid-pass must not trigger stagnation.");
        budget.NotifySafeWinImprovement(usedPaidPotion: false);
        Check(budget.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Verified suffix win must refresh anchor (passesSince=0).");

        // Full pass 3 (passesSince=1) -> still open; Full pass 4 (passesSince=2, nodesSince=600>=500) -> Stagnation!
        budget.BeginDeterministicPass(isFullPass: true);
        budget.CompleteDeterministicFullPass(1_200, 3);
        Check(budget.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.None,
            "Expected passesSince=1 after verified suffix refresh.");
        budget.BeginDeterministicPass(isFullPass: true);
        budget.CompleteDeterministicFullPass(1_500, 4);
        Check(budget.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.Stagnation,
            "Expected Stagnation at passesSince=2 and nodesSince=600.");

        // Same-wave first win crossing baseTotalNodes must NOT wastefully extend.
        HotSearchBudget sameWaveWin = new(
            sw, 1_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicBaseTotalNodes: 1_000,
            deterministicUnwonExtendTotalNodes: 3_000);
        sameWaveWin.SyncDeterministicCommittedParents(1_050);
        sameWaveWin.NotifyVictory();
        Check(sameWaveWin.EvaluateDeterministicBoundary(true, true, out bool justExt) == DeterministicStopKind.BaseNodeLimit
            && !justExt && !sameWaveWin.IsExtended,
            "Same-wave win crossing base budget must stop at BaseNodeLimit without extending.");

        // Unwon crossing baseTotalNodes extends once, then stops immediately on ExtendedFirstWin.
        HotSearchBudget extWin = new(
            sw, 1_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicBaseTotalNodes: 1_000,
            deterministicUnwonExtendTotalNodes: 3_000);
        extWin.SyncDeterministicCommittedParents(1_050);
        Check(extWin.EvaluateDeterministicBoundary(true, true, out bool extNow) == DeterministicStopKind.None
            && extNow && extWin.IsExtended,
            "Unwon pass crossing base budget must extend.");
        extWin.SyncDeterministicCommittedParents(1_200);
        extWin.NotifyVictory();
        Check(extWin.EvaluateDeterministicBoundary(true, true, out _) == DeterministicStopKind.ExtendedFirstWin
            && extWin.IsExtended,
            "Verified first win during extension must trigger ExtendedFirstWin.");
    }

    private static void VerifyWatchdogSeparation()
    {
        Stopwatch sw = Stopwatch.StartNew();
        HotSearchBudget detNoWatchdog = new(
            sw, softTimeBudgetMilliseconds: 1, CancellationToken.None,
            deterministicNodeMode: true,
            safetyWatchdogMilliseconds: 0);
        HotSearchBudget detLongWatchdog = new(
            sw, softTimeBudgetMilliseconds: 1, CancellationToken.None,
            deterministicNodeMode: true,
            safetyWatchdogMilliseconds: 60_000);
        HotSearchBudget detShortWatchdog = new(
            sw, softTimeBudgetMilliseconds: 60_000, CancellationToken.None,
            deterministicNodeMode: true,
            safetyWatchdogMilliseconds: 15);
        HotSearchBudget legacyShort = new(
            sw, softTimeBudgetMilliseconds: 1, CancellationToken.None,
            deterministicNodeMode: false);

        while (sw.ElapsedMilliseconds < 25)
            Thread.Sleep(2);

        Check(!detNoWatchdog.IsTimeExpired && !detNoWatchdog.IsSafetyWatchdogTriggered,
            "BudgetOverrideMilliseconds=1ms leaked into det_node_v1 without watchdog.");
        Check(!detLongWatchdog.IsTimeExpired && !detLongWatchdog.IsSafetyWatchdogTriggered,
            "BudgetOverrideMilliseconds=1ms leaked into det_node_v1 with 60s watchdog.");
        Check(legacyShort.IsTimeExpired,
            "Legacy 1ms budget failed to expire.");
        Check(!detShortWatchdog.IsSafetyWatchdogTriggered,
            "Unpolled watchdog should stay unlatched until polled.");
        Check(detShortWatchdog.IsTimeExpired
            && detShortWatchdog.IsSafetyWatchdogTriggered
            && detShortWatchdog.DetStopKind == DeterministicStopKind.SafetyWatchdog,
            "Single poll of IsTimeExpired must latch IsSafetyWatchdogTriggered and SafetyWatchdog.");

        // Fight-level watchdog latch persists across subsequent clean solves / error unwind paths.
        SpecBatchEvaluator.FightWatchdogLatch latch = new();
        Check(!latch.Triggered, "Fresh FightWatchdogLatch should be false.");
        latch.Record(false);
        Check(!latch.Triggered, "Record(false) must not trip FightWatchdogLatch.");
        latch.Record(true);
        Check(latch.Triggered, "Record(true) must trip FightWatchdogLatch.");
        latch.Record(false);
        Check(latch.Triggered, "Subsequent Record(false) must never clear FightWatchdogLatch.");
    }

    private static void VerifySharedExtensionAllowance()
    {
        SearchPolicySnapshot basePolicy = CreateBasePolicy();
        SpecBatchEvaluator.DeterministicBudgetConfig cfg = new()
        {
            Enabled = true,
            BaseTotalNodes = 100_000,
            UnwonExtendTotalNodes = 400_000,
            MaxExtendSolvesPerFight = 1,
        };
        SpecBatchEvaluator.FightExtensionAllowance allowance = new(cfg.MaxExtendSolvesPerFight);

        // 1) Setup solve eligible, but does NOT actually extend -> allowance preserved.
        SearchPolicySnapshot setupEligible = SpecBatchEvaluator.ApplyDeterministicPolicy(basePolicy, cfg, allowance, out bool allowed1);
        Check(allowed1 && setupEligible.DeterministicUnwonExtendTotalNodes == 400_000,
            "First solve should be offered extension.");
        Check(!allowance.RecordSolveOutcome(wasBudgetExtended: false) && allowance.CanExtend && allowance.Remaining == 1,
            "Mere eligibility must not consume per-fight extension allowance.");

        // 2) Turn-setup solve actually extends -> allowance consumed immediately BEFORE stamp validation.
        SearchPolicySnapshot setupExt = SpecBatchEvaluator.ApplyDeterministicPolicy(basePolicy, cfg, allowance, out bool allowed2);
        Check(allowed2 && setupExt.DeterministicUnwonExtendTotalNodes == 400_000,
            "Unconsumed allowance should remain offered.");
        Check(allowance.RecordSolveOutcome(wasBudgetExtended: true) && !allowance.CanExtend && allowance.Remaining == 0 && allowance.ConsumedSolves == 1,
            "Actual extension must consume shared allowance.");

        // 3) Simulated failed stamp validation triggering same-turn play-state retry -> base budget only!
        SearchPolicySnapshot playRetry = SpecBatchEvaluator.ApplyDeterministicPolicy(basePolicy, cfg, allowance, out bool allowed3);
        Check(!allowed3 && playRetry.DeterministicBaseTotalNodes == 100_000 && playRetry.DeterministicUnwonExtendTotalNodes == 0,
            "Same-turn play-state retry after setup extension must stay on base budget.");

        // 4) Later replan in same fight -> still base budget only!
        SearchPolicySnapshot laterReplan = SpecBatchEvaluator.ApplyDeterministicPolicy(basePolicy, cfg, allowance, out bool allowed4);
        Check(!allowed4 && laterReplan.DeterministicUnwonExtendTotalNodes == 0,
            "Subsequent replans must stay on base budget.");

        // 5) Deferred extension: unwon pass completing/certifying exhaustion at base cap must NOT latch IsExtended or debit allowance.
        Stopwatch sw = Stopwatch.StartNew();
        HotSearchBudget deferred = new(
            sw, 60_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicBaseTotalNodes: 1_000,
            deterministicUnwonExtendTotalNodes: 3_000);
        deferred.SyncDeterministicCommittedParents(1_050);
        DeterministicStopKind endOfPassKind = deferred.EvaluateDeterministicBoundary(
            allowStagnation: true, allowExtendedFirstWin: true, out bool endJustExt, allowExtension: false);
        Check(endOfPassKind == DeterministicStopKind.None && !endJustExt && !deferred.IsExtended,
            "Completed/exhausted unwon pass with allowExtension=false must not latch IsExtended.");
        SpecBatchEvaluator.FightExtensionAllowance certifiedAllowance = new(1);
        Check(!certifiedAllowance.RecordSolveOutcome(deferred.IsExtended) && certifiedAllowance.Remaining == 1,
            "Certified exhaustion must not spend FightExtensionAllowance.");

        // Only when the coordinator actually continues searching (allowExtension=true) is extension latched.
        DeterministicStopKind resumeKind = deferred.EvaluateDeterministicBoundary(
            allowStagnation: false, allowExtendedFirstWin: false, out bool resumeJustExt, allowExtension: true);
        Check(resumeKind == DeterministicStopKind.None && resumeJustExt && deferred.IsExtended,
            "Resuming unwon pass with allowExtension=true must latch IsExtended.");

        // Single wave crossing BOTH base and extend caps cannot search any extended nodes -> stop BaseNodeLimit without extending.
        HotSearchBudget overshoot = new(
            sw, 60_000, CancellationToken.None,
            deterministicNodeMode: true,
            deterministicBaseTotalNodes: 1_000,
            deterministicUnwonExtendTotalNodes: 2_000);
        overshoot.SyncDeterministicCommittedParents(2_500);
        DeterministicStopKind overshootKind = overshoot.EvaluateDeterministicBoundary(
            allowStagnation: false, allowExtendedFirstWin: false, out bool overshootExt, allowExtension: true);
        Check(overshootKind == DeterministicStopKind.BaseNodeLimit && !overshootExt && !overshoot.IsExtended,
            "Single wave overshooting extend cap must stop at BaseNodeLimit without debiting extension.");
    }

    private static void VerifyWidenAfterAndEarlyWidths()
    {
        // Legacy mode unchanged: HitTurnNodeLimit + TurnLimit returns null once at 2M, and WidenBeam clamps to 2M.
        SolverSearchProfile at2M = SolverSearchProfile.Wide(640, 2_000_000);
        HotPassOutcome mixedHorizon = default(HotPassOutcome) with
        {
            StopReason = SearchStopReason.TurnLimit,
            Stats = new HotWaveStats { HitTurnNodeLimit = true, HitBeamLimit = true },
        };
        Check(HotSearchCoordinator.WidenAfter(at2M, in mixedHorizon, 1_920, true) is null,
            "Legacy WidenAfter behavior changed on TurnLimit+HitTurnNodeLimit.");

        // det_node_v1 mode: unified 4M ceiling, no 2M WidenBeam clamp, no HitTurnNodeLimit (or HitTurnNodeLimit+HitParentLimit) stranding, finite termination.
        foreach (SearchStopReason reason in new[] { SearchStopReason.TurnLimit, SearchStopReason.BossStagnation, SearchStopReason.ProgressStall })
        {
            foreach (bool hitBeam in new[] { true, false })
            {
                foreach (bool hitParent in new[] { false, true })
                {
                    HotPassOutcome pass = default(HotPassOutcome) with
                    {
                        StopReason = reason,
                        Stats = new HotWaveStats { HitTurnNodeLimit = true, HitParentLimit = hitParent, HitBeamLimit = hitBeam },
                    };
                    foreach (int startNodes in new[] { 520_000, 4_000_000 })
                    {
                        SolverSearchProfile cur = SolverSearchProfile.Wide(640, startNodes);
                        int steps = 0;
                        bool sawAbove2M = startNodes > 2_000_000;
                        while (HotSearchCoordinator.WidenAfter(
                            cur, in pass, widthCeiling: 2_560, victoryHasUpside: true,
                            memberNodeCeiling: 4_000_000, allowHorizonWiden: true, deterministicMode: true) is { } next)
                        {
                            steps++;
                            Check(steps <= 16, $"WidenAfter exceeded finite step bound for {reason} (hitBeam={hitBeam}, hitParent={hitParent}).");
                            Check(HotSearchCoordinator.IsStrictProfileAdvance(cur, next),
                                $"WidenAfter did not strictly advance: {cur} -> {next}");
                            Check(next.MaxExpandedNodes >= cur.MaxExpandedNodes && next.MaxExpandedNodes <= 4_000_000,
                                $"WidenAfter node limit out of bounds: {cur.MaxExpandedNodes} -> {next.MaxExpandedNodes}");
                            if (next.MaxExpandedNodes > 2_000_000)
                                sawAbove2M = true;
                            cur = next;
                        }
                        Check(sawAbove2M && cur.MaxExpandedNodes == 4_000_000 && cur.BeamWidth == 2_560,
                            $"Mixed-cap horizon widening stranded for {reason} (hitBeam={hitBeam}, hitParent={hitParent}, startNodes={startNodes}): ended at W={cur.BeamWidth}, N={cur.MaxExpandedNodes}");
                    }
                }
            }
        }

        // Negative guards: HitParentLimit without HitTurnNodeLimit, allowHorizonWiden=false, or non-horizon stop still block widening at node ceiling.
        SolverSearchProfile at4M = SolverSearchProfile.Wide(640, 4_000_000);
        HotPassOutcome parentOnlyHorizon = default(HotPassOutcome) with
        {
            StopReason = SearchStopReason.TurnLimit,
            Stats = new HotWaveStats { HitParentLimit = true, HitTurnNodeLimit = false, HitBeamLimit = true },
        };
        Check(HotSearchCoordinator.WidenAfter(at4M, in parentOnlyHorizon, 2_560, true, 4_000_000, allowHorizonWiden: true, deterministicMode: true) is null,
            "Pure HitParentLimit without HitTurnNodeLimit should remain blocked at ceiling.");
        HotPassOutcome bothCapsHorizon = default(HotPassOutcome) with
        {
            StopReason = SearchStopReason.TurnLimit,
            Stats = new HotWaveStats { HitParentLimit = true, HitTurnNodeLimit = true, HitBeamLimit = true },
        };
        Check(HotSearchCoordinator.WidenAfter(at4M, in bothCapsHorizon, 2_560, true, 4_000_000, allowHorizonWiden: false, deterministicMode: true) is null,
            "Mixed-cap horizon widening must stay disabled when allowHorizonWiden=false.");
        HotPassOutcome bothCapsPruned = bothCapsHorizon with { StopReason = SearchStopReason.PrunedFrontierExhausted };
        Check(HotSearchCoordinator.WidenAfter(at4M, in bothCapsPruned, 2_560, true, 4_000_000, allowHorizonWiden: true, deterministicMode: true) is null,
            "Non-horizon stop with HitParentLimit must remain blocked at ceiling.");

        // Verify WidenBeam itself never clamps 3M/4M down to 2M when nodeCeiling=4M.
        SolverSearchProfile wide3M = SolverSearchProfile.Wide(960, 3_000_000);
        SolverSearchProfile wide1280 = HotSearchCoordinator.WidenBeam(wide3M, 1_280, nodeCeiling: 4_000_000, deterministicMode: true);
        Check(wide1280.BeamWidth == 1_280 && wide1280.MaxExpandedNodes == 4_000_000,
            $"WidenBeam clamped unexpectedly: {wide1280}");

        // Verify EarlyWidths preserves legacy <= 1920 and avoids shrinking > 1920.
        Check(HotSearchCoordinator.EarlyWidths(640) == (640, 640), "EarlyWidths(640) regressed.");
        Check(HotSearchCoordinator.EarlyWidths(960) == (1_200, 1_200), "EarlyWidths(960) regressed.");
        Check(HotSearchCoordinator.EarlyWidths(1_920) == (1_920, 1_920), "EarlyWidths(1920) regressed.");
        Check(HotSearchCoordinator.EarlyWidths(2_240) == (2_240, 2_240), "EarlyWidths(2240) shrank below beam width.");
        Check(HotSearchCoordinator.EarlyWidths(2_560) == (2_560, 2_560), "EarlyWidths(2560) shrank below beam width.");
    }

    private static void VerifyMemoryStructSizes()
    {
        int nodeBytes = Unsafe.SizeOf<HotSearchNode>();
        int choiceBytes = Unsafe.SizeOf<HotChoiceSelection>();
        Check(nodeBytes > 0 && choiceBytes > 0, "Invalid HotNodeArena element sizes.");
        Console.WriteLine($"  sizeof(HotSearchNode)={nodeBytes}B sizeof(HotChoiceSelection)={choiceBytes}B chunk4096_node_kib={(nodeBytes * 4096) / 1024.0:F1}");
    }

    private static SolverResult CreateMinimalSolverResult(IntentForecast forecast)
    {
        Dictionary<int, int> turnMap = new() { [1] = 0 };
        return new SolverResult
        {
            StartTurnNumber = 1,
            TurnSetupChoices = [],
            BestNode = new SelectedSearchPlan([], 0, 0.0),
            Snapshot = new SolverSnapshot(
                HasRisk: false, PlayerDead: false, AllEnemiesDead: true,
                PlayerHp: 80, PlayerMaxHp: 80, CumulativePlayerHpLost: 0, RecoveredPlayerHp: 0,
                DeathSaveRelicHpRestored: 0, LongTermResourceValue: 0, AngerCopiesGenerated: 0,
                ProjectedPlayerHp: 80, PlayerBlock: 0, EnemyHp: 0, AliveEnemyCount: 0,
                Energy: 3, Stars: 0, HandCount: 5, OutstandingStolenResource: 0,
                Turn: 1, ShufflesCrossed: 0, BoundaryReason: SearchBoundaryReason.None,
                PredictionGaps: []),
            Forecast = forecast,
            ExpandedNodes = 10,
            DominatedActionsPruned = 0,
            TopQueueActionsDropped = 0,
            ActionAdmissionRepresentativesProtected = 0,
            DuplicateCardBranchesPruned = 0,
            ChoiceBranchesEvaluated = 0,
            ShuffleBranchesPruned = 0,
            SoldHpBranchesPruned = 0,
            HpInvestmentBranchesProtected = 0,
            ReplayCount = 0,
            ForkCount = 0,
            TransitionCount = 10,
            ReusedNodeSnapshots = 0,
            TranspositionBranchesPruned = 0,
            RepeatableNoProgressBranchesPruned = 0,
            StandPatProbes = 0,
            TransitionCacheHits = 0,
            WorkerAllocatedBytes = 0,
            Gen0Collections = 0,
            Gen1Collections = 0,
            Gen2Collections = 0,
            GcPauseDuration = TimeSpan.Zero,
            WorkerYieldCount = 0,
            SearchedTurns = 1,
            BoundaryReason = SearchBoundaryReason.None,
            UnavoidableHpLost = 0,
            SoldHp = 0,
            FutureSoldHp = 0,
            BattleHpLostSoFar = 0,
            ProjectedBattleHpLost = 0,
            BattlePotionsUsedSoFar = 0,
            BattlePotionIdsUsedSoFar = [],
            PlannedPotionIds = [],
            PotionRewardOutlook = default,
            PotionCount = 0,
            ExplicitPotionCount = 0,
            PotionHpSaved = 0,
            PotionHpRequired = 0,
            PotionBranchesRejected = 0,
            TheftPolicy = null,
            OutstandingStolenResource = 0,
            SoldHpByTurn = turnMap,
            HpLostByTurn = turnMap,
            HpRecoveredByTurn = turnMap,
            PostCombatRelicHeal = 0,
            EnemyHpLostByTurn = turnMap,
            MaxBlockByTurn = turnMap,
            ActualBlockByTurn = turnMap,
            EnergyLeftByTurn = turnMap,
            PotionCountByTurn = turnMap,
            PotionStrategicCostByTurn = turnMap,
            KillsAfterAction = new Dictionary<int, IReadOnlyList<string>>(),
            CombatEndedTurn = 1,
            DeathTurn = null,
            OnlyDeathRoutesFound = false,
            IsActEndingBoss = false,
            BossHpRelief = BossHpRelief.None,
            Elapsed = TimeSpan.FromMilliseconds(1),
            Continuations = [],
        };
    }

    private static void VerifyDefaultOffSerializedPayloadParity()
    {
        string[] addedSolverResultProps =
        [
            nameof(SolverResult.CompletedFullPassCount),
            nameof(SolverResult.TotalCommittedParents),
            nameof(SolverResult.TotalCommittedChildren),
            nameof(SolverResult.RetiredPortfolioModesMask),
            nameof(SolverResult.SafetyWatchdogTriggered),
            nameof(SolverResult.DeterministicStopKind),
            nameof(SolverResult.PeakNodeArenaCount),
            nameof(SolverResult.PeakChoiceArenaCount),
            nameof(SolverResult.PeakPackedStateBytes),
            nameof(SolverResult.PeakCompactionCombinedPackedBytes),
            nameof(SolverResult.PeakTranspositionCount),
            nameof(SolverResult.DeterministicBoundaryTrace),
        ];

        IntentForecast dummyForecast = (IntentForecast)RuntimeHelpers.GetUninitializedObject(typeof(IntentForecast));
        SolverResult defaultOff = CreateMinimalSolverResult(dummyForecast);
        defaultOff.CompletedPassCount = 2;
        byte[] offRouteBytes = SolvedRouteCache.SerializeRoute(defaultOff);
        using (JsonDocument doc = JsonDocument.Parse(offRouteBytes))
        {
            HashSet<string> props = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            foreach (string added in addedSolverResultProps)
            {
                Check(!props.Contains(added),
                    $"Default-OFF SolvedRouteCache payload leaked det_node_v1 property '{added}'.");
            }
            Check(props.Contains(nameof(SolverResult.EarlyStopTriggered))
                && props.Contains(nameof(SolverResult.CompletedPassCount))
                && props.Contains(nameof(SolverResult.TotalTranspositionPrunes)),
                "Pre-existing Plan B SolverResult properties missing from SolvedRouteCache payload.");
        }

        // Enabled det_node_v1 values emit and round-trip cleanly.
        SolverResult detOn = CreateMinimalSolverResult(dummyForecast);
        detOn.CompletedFullPassCount = 3;
        detOn.TotalCommittedParents = 1_234;
        detOn.TotalCommittedChildren = 5_678;
        detOn.RetiredPortfolioModesMask = 2;
        detOn.SafetyWatchdogTriggered = true;
        detOn.DeterministicStopKind = nameof(DeterministicStopKind.SafetyWatchdog);
        detOn.PeakNodeArenaCount = 4096;
        detOn.PeakChoiceArenaCount = 512;
        detOn.PeakPackedStateBytes = 131_072;
        detOn.PeakCompactionCombinedPackedBytes = 262_144;
        detOn.PeakTranspositionCount = 2048;
        detOn.DeterministicBoundaryTrace = ["M1:det=SafetyWatchdog"];
        byte[] detRouteBytes = SolvedRouteCache.SerializeRoute(detOn);
        using (JsonDocument doc = JsonDocument.Parse(detRouteBytes))
        {
            HashSet<string> props = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            foreach (string added in addedSolverResultProps)
                Check(props.Contains(added), $"det_node_v1 SolvedRouteCache payload missing '{added}'.");
        }
        SolverResult restored = SolvedRouteCache.DeserializeRoute(detRouteBytes, dummyForecast);
        Check(restored.CompletedFullPassCount == 3
            && restored.TotalCommittedParents == 1_234
            && restored.TotalCommittedChildren == 5_678
            && restored.RetiredPortfolioModesMask == 2
            && restored.SafetyWatchdogTriggered
            && restored.DeterministicStopKind == nameof(DeterministicStopKind.SafetyWatchdog)
            && restored.PeakNodeArenaCount == 4096
            && restored.PeakChoiceArenaCount == 512
            && restored.PeakPackedStateBytes == 131_072
            && restored.PeakCompactionCombinedPackedBytes == 262_144
            && restored.PeakTranspositionCount == 2048
            && restored.DeterministicBoundaryTrace is ["M1:det=SafetyWatchdog"],
            "det_node_v1 SolvedRouteCache round-trip mismatch.");

        // Default-OFF FightOutcomeRecord omits all 20 added det_node_v1 JSON properties.
        string[] addedOutcomeKeys =
        [
            "stop_reason", "det_stop_kind", "early_stop_triggered", "stagnation_early_stop_triggered",
            "was_budget_extended", "extended_solve_count", "completed_pass_count", "completed_full_pass_count",
            "committed_parents", "committed_children", "retired_modes_mask", "watchdog_hit",
            "peak_node_arena_count", "peak_choice_arena_count", "peak_packed_state_bytes",
            "peak_compaction_combined_packed_bytes", "peak_transposition_count",
            "peak_working_set_mb", "process_peak_working_set_mb", "end_working_set_mb",
            "det_boundary_trace",
        ];
        FightOutcomeRecord offOutcome = new()
        {
            FightId = "f1",
            Tier = "t",
            Group = "g",
            CharacterId = "IRONCLAD",
            EncounterId = "TEST",
            Boundary = "None",
        };
        using (JsonDocument doc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(offOutcome)))
        {
            HashSet<string> keys = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            foreach (string added in addedOutcomeKeys)
                Check(!keys.Contains(added), $"Default-OFF FightOutcomeRecord leaked '{added}'.");
        }
        FightOutcomeRecord detOutcome = offOutcome with
        {
            ProcessPeakWorkingSetMb = 512.25,
            EndWorkingSetMb = 300.5,
        };
        using (JsonDocument doc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(detOutcome)))
        {
            HashSet<string> keys = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            Check(keys.Contains("process_peak_working_set_mb")
                && keys.Contains("end_working_set_mb")
                && !keys.Contains("peak_working_set_mb"),
                "Renamed process_peak_working_set_mb / end_working_set_mb contract mismatch.");
        }
    }
}

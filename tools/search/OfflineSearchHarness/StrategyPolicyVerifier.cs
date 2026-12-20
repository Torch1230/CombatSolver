using System.Diagnostics;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace OfflineSearchHarness;

/// <summary>
/// 端到端策略政策校验器（<c>--verify-strategy-policies</c>）：
/// 完整执行 7 组确定性离线回归套件（共 40 项校验），逐项记录并汇总 <c>[PASS]</c>/<c>[FAIL]</c> 结果，
/// 任意断言失败不遮蔽后续校验，全部执行结束后若存在失败则返回非零退出码：
/// <list type="bullet">
///   <item><description>Suite A：HotKernel 全部 11 项局外成长来源单步精算（<c>s.Growth[0..10]</c> 与 <c>s.LongTermResourceValue</c>）。</description></item>
///   <item><description>Suite B：HotSearch 局外成长端到端（Stage-1 禁止 0 成长早停、零预算禁止卖血吃 Feed、<c>IgnoreLongTermRewards</c> 含燃烧之血覆盖）。</description></item>
///   <item><description>Suite C：HotSearch 卡遗物端到端（攻击计数遗物 Nunchaku/PenNib、回合计数遗物 HappyFlower、肉块阈值净收益 vs 保本/净亏卖血）。</description></item>
///   <item><description>Suite D：<c>BrightestFlameMaxHpLossLimit</c> 端到端（对照组放行 vs 上限 0 绝对禁打）。</description></item>
///   <item><description>Suite G：<c>RetainCardRandomness</c> 端到端（发现/富足候选过滤与搜索禁打）。</description></item>
/// </list>
/// </summary>
internal static class StrategyPolicyVerifier
{
    private const int GrowthCount = 11;
    private const string SuiteAName = "Suite A: HotKernel All 11 Out-of-Combat Growth Sources";
    private const string SuiteBName = "Suite B: HotSearch Out-of-Combat Growth End-to-End";
    private const string SuiteCName = "Suite C: HotSearch Relic Counter End-to-End";
    private const string SuiteDName = "Suite D: BrightestFlameMaxHpLossLimit End-to-End";
    private const string SuiteEName = "Suite E: Theft Encounter Preservation End-to-End";
    private const string SuiteFName = "Suite F: EntropicBrew & Generated Potion Policy End-to-End";
    private const string SuiteGName = "Suite G: Retain Card Randomness End-to-End";
    private static readonly string[] AllSuiteNames = [SuiteAName, SuiteBName, SuiteCName, SuiteDName, SuiteEName, SuiteFName, SuiteGName];

    internal sealed record CheckOutcome(string Suite, string Name, bool Passed, long ElapsedMs, string? Error);

    private static string ResolveRepoRoot()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));

    public static int Run(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"--verify-strategy-policies 不接受额外参数：{string.Join(" ", args)}");
            return 2;
        }

        Stopwatch totalSw = Stopwatch.StartNew();
        Console.WriteLine("=== --verify-strategy-policies ===");

        HarnessLog.TraceInit = false;
        HarnessLog.VerboseGameLog = false;
        HarnessLog.Language = "eng";

        string repoRoot = ResolveRepoRoot();
        MainLoopContext loop = new();
        HarnessOptions modOptions = new()
        {
            Profile = "Medium",
            MaxDegreeOfParallelism = 1,
            BudgetMilliseconds = 15_000,
            PotionPolicy = "Smart",
            SearchMode = "Coordinator",
            WorkspaceDirectory = Path.Combine(repoRoot, ".local", "offline-harness"),
            OutputDirectory = Path.Combine(repoRoot, ".local", "offline-harness", "strategy-policy-verifier"),
        };

        try
        {
            GameBootstrap.EnsureBootstrapped(loop, modOptions);

            List<CheckOutcome> outcomes = VerifyAll(loop);

            Console.WriteLine();
            Console.WriteLine("=== --verify-strategy-policies SUMMARY ===");
            foreach (CheckOutcome outcome in outcomes)
            {
                if (outcome.Passed)
                    Console.WriteLine($"[PASS] {outcome.Suite} | {outcome.Name} ({outcome.ElapsedMs} ms)");
                else
                    Console.WriteLine($"[FAIL] {outcome.Suite} | {outcome.Name} ({outcome.ElapsedMs} ms): {outcome.Error}");
            }

            int totalChecks = outcomes.Count;
            int passedChecks = outcomes.Count(static o => o.Passed);
            int failedChecks = totalChecks - passedChecks;
            int passedSuites = AllSuiteNames.Count(suite =>
            {
                List<CheckOutcome> suiteOutcomes = outcomes.Where(o => o.Suite == suite).ToList();
                return suiteOutcomes.Count > 0 && suiteOutcomes.All(static o => o.Passed);
            });

            if (failedChecks > 0)
            {
                Console.Error.WriteLine(
                    $"[FAIL] --verify-strategy-policies: {passedSuites}/{AllSuiteNames.Length} suites passed, " +
                    $"{passedChecks}/{totalChecks} checks passed, {failedChecks} failed in {totalSw.ElapsedMilliseconds} ms");
                foreach (CheckOutcome failure in outcomes.Where(static o => !o.Passed))
                    Console.Error.WriteLine($"  [FAIL] {failure.Suite} | {failure.Name}: {failure.Error}");
                return 1;
            }

            Console.WriteLine(
                $"ALL --verify-strategy-policies CHECKS PASSED: {passedSuites}/{AllSuiteNames.Length} suites, " +
                $"{passedChecks}/{totalChecks} checks in {totalSw.ElapsedMilliseconds} ms");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --verify-strategy-policies: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
            ModRuntime.Session?.Dispose();
            ModRuntime.FlushDiagnostics();
        }
    }

    internal static List<CheckOutcome> VerifyAll(MainLoopContext loop)
    {
        List<CheckOutcome> outcomes = new(40);

        RunSuite(outcomes, SuiteAName, () => RunSuiteA_HotKernelAll11GrowthSources(loop, outcomes));
        RunSuite(outcomes, SuiteBName, () => RunSuiteB_HotSearchGrowthEndToEnd(loop, outcomes));
        RunSuite(outcomes, SuiteCName, () => RunSuiteC_HotSearchRelicCountersEndToEnd(loop, outcomes));
        RunSuite(outcomes, SuiteDName, () => RunSuiteD_BrightestFlameLimitEndToEnd(loop, outcomes));
        RunSuite(outcomes, SuiteEName, () => RunSuiteE_TheftEncounterPreservationEndToEnd(loop, outcomes));
        RunSuite(outcomes, SuiteFName, () => RunSuiteF_EntropicAndGeneratedPotionPolicyEndToEnd(loop, outcomes));
        RunSuite(outcomes, SuiteGName, () => RunSuiteG_RetainCardRandomnessEndToEnd(loop, outcomes));

        return outcomes;
    }

    private static void RunSuite(List<CheckOutcome> outcomes, string suiteName, Action runSuite)
    {
        int startIndex = outcomes.Count;
        runSuite();
        int suiteTotal = outcomes.Count - startIndex;
        int suitePassed = 0;
        for (int i = startIndex; i < outcomes.Count; i++)
        {
            if (outcomes[i].Passed)
                suitePassed++;
        }

        string status = suiteTotal > 0 && suitePassed == suiteTotal ? "PASS" : "FAIL";
        Console.WriteLine($"[{status}] {suiteName} ({suitePassed}/{suiteTotal} checks)");
    }

    private static void RunCheck(List<CheckOutcome> outcomes, string suiteName, string checkName, Action body)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            body();
            sw.Stop();
            outcomes.Add(new CheckOutcome(suiteName, checkName, Passed: true, sw.ElapsedMilliseconds, Error: null));
            Console.WriteLine($"  [PASS] {checkName} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            string error = $"{ex.GetType().Name}: {ex.Message}";
            outcomes.Add(new CheckOutcome(suiteName, checkName, Passed: false, sw.ElapsedMilliseconds, Error: error));
            Console.Error.WriteLine($"  [FAIL] {checkName} ({sw.ElapsedMilliseconds} ms): {error}");
            RealCombatDriver.CleanupActiveRun();
        }
    }

    // =========================================================================
    // Suite A: HotKernel All 11 Out-of-Combat Growth Sources
    // =========================================================================

    private static void RunSuiteA_HotKernelAll11GrowthSources(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        // A0: HandOfGreed (Fatal kill) -> Growth[0] == 1, LongTermResourceValue == 20
        RunCheck(outcomes, SuiteAName, "A0/HandOfGreed", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA00",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    Cards = [new CardInjectionSpec("HAND_OF_GREED")],
                },
                enemyHpBySlot: [10]);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            int goldBefore = s.Gold;

            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "HAND_OF_GREED", targetEnemySlot: 0);
            AssertExactGrowth(in s, expectedIndex: 0, expectedCount: 1, expectedLongTermValue: 20, "A0/HandOfGreed");
            Check(s.Gold == goldBefore + 20, $"A0/HandOfGreed: expected Gold={goldBefore + 20}, got {s.Gold}.");
        });

        // A1: TheHunt (Fatal kill) -> Growth[1] == 1, LongTermResourceValue == 25
        RunCheck(outcomes, SuiteAName, "A1/TheHunt", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "SILENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA01",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 60,
                    Cards = [new CardInjectionSpec("THE_HUNT")],
                },
                enemyHpBySlot: [5]);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;

            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "THE_HUNT", targetEnemySlot: 0);
            AssertExactGrowth(in s, expectedIndex: 1, expectedCount: 1, expectedLongTermValue: 25, "A1/TheHunt");
        });

        // A2: Feed (Fatal kill) -> Growth[2] == 1, LongTermResourceValue == 0, Player.MaxHp += 3
        RunCheck(outcomes, SuiteAName, "A2/Feed", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA02",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    Cards = [new CardInjectionSpec("FEED")],
                },
                enemyHpBySlot: [5]);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            int maxHpBefore = s.Player.MaxHp;

            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "FEED", targetEnemySlot: 0);
            AssertExactGrowth(in s, expectedIndex: 2, expectedCount: 1, expectedLongTermValue: 0, "A2/Feed");
            Check(s.Player.MaxHp == maxHpBefore + 3,
                $"A2/Feed: expected Player.MaxHp={maxHpBefore + 3}, got {s.Player.MaxHp}.");
        });

        // A3: Royalties x2 plays -> Growth[3] == 2, LongTermResourceValue == 60
        RunCheck(outcomes, SuiteAName, "A3/Royalties-x2", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "REGENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA03",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 75,
                    PlayerHp = 65,
                    ExtraEnergy = 2,
                    Cards = [new CardInjectionSpec("ROYALTIES"), new CardInjectionSpec("ROYALTIES")],
                });

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;

            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "ROYALTIES", targetEnemySlot: -1);
            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "ROYALTIES", targetEnemySlot: -1);
            AssertExactGrowth(in s, expectedIndex: 3, expectedCount: 2, expectedLongTermValue: 60, "A3/Royalties-x2");
        });

        // A4: Alchemize (open belt == 1/20, Sozu == 0/0, full belt == 0/0)
        RunCheck(outcomes, SuiteAName, "A4/Alchemize", () =>
        {
            HotExecScratch scratch = new();

            // A4a: open belt
            CombatState openCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "SILENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA04A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards = [new CardInjectionSpec("ALCHEMIZE")],
                });
            HotRootBundle openRoot = HotRootBuilder.BuildFromLive(openCombat);
            CombatHotState sOpen = openRoot.RootState;
            HotColdSidecar? coldOpen = openRoot.RootCold;
            PlayCardInHotKernel(ref sOpen, ref coldOpen, openRoot.Rules, scratch, "ALCHEMIZE", targetEnemySlot: -1);
            AssertExactGrowth(in sOpen, expectedIndex: 4, expectedCount: 1, expectedLongTermValue: 20, "A4a/Alchemize-OpenBelt");

            // A4b: Sozu blocks potion procurement -> 0
            CombatState sozuCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "SILENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA04B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["SOZU"],
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards = [new CardInjectionSpec("ALCHEMIZE")],
                });
            HotRootBundle sozuRoot = HotRootBuilder.BuildFromLive(sozuCombat);
            CombatHotState sSozu = sozuRoot.RootState;
            HotColdSidecar? coldSozu = sozuRoot.RootCold;
            PlayCardInHotKernel(ref sSozu, ref coldSozu, sozuRoot.Rules, scratch, "ALCHEMIZE", targetEnemySlot: -1);
            AssertExactGrowth(in sSozu, expectedIndex: 4, expectedCount: 0, expectedLongTermValue: 0, "A4b/Alchemize-Sozu");

            // A4c: full belt blocks potion procurement -> 0 (RealCombatDriver keeps >=3 slots, so fill all 3)
            CombatState fullCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "SILENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA04C",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PotionSlotCount = 3,
                    Potions = ["FIRE_POTION", "BLOCK_POTION", "ENERGY_POTION"],
                    Cards = [new CardInjectionSpec("ALCHEMIZE")],
                });
            Player fullPlayer = LocalContext.GetMe(fullCombat)!;
            Check(fullPlayer.PotionSlots.Count == 3 && fullPlayer.PotionSlots.All(static p => p != null),
                $"A4c/Alchemize-FullBelt: expected full 3-slot potion belt (0 empty slots), got slots={fullPlayer.PotionSlots.Count}, empty={fullPlayer.PotionSlots.Count(static p => p == null)}.");
            HotRootBundle fullRoot = HotRootBuilder.BuildFromLive(fullCombat);
            CombatHotState sFull = fullRoot.RootState;
            HotColdSidecar? coldFull = fullRoot.RootCold;
            PlayCardInHotKernel(ref sFull, ref coldFull, fullRoot.Rules, scratch, "ALCHEMIZE", targetEnemySlot: -1);
            AssertExactGrowth(in sFull, expectedIndex: 4, expectedCount: 0, expectedLongTermValue: 0, "A4c/Alchemize-FullBelt");
        });

        // A5: GeneticAlgorithm (HasDeckVersion true vs false)
        RunCheck(outcomes, SuiteAName, "A5/GeneticAlgorithm", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "DEFECT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA05",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Cards = [new CardInjectionSpec("GENETIC_ALGORITHM")],
                });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);

            CombatHotState sDeck = root.RootState;
            HotColdSidecar? coldDeck = root.RootCold;
            int idxDeck = FindHandCardIndex(in sDeck, root.Rules, "GENETIC_ALGORITHM");
            Check((sDeck.Cards[idxDeck].Flags & HotCardFlags.HasDeckVersion) != 0,
                "A5/GeneticAlgorithm: expected deck-injected card to have HasDeckVersion=true.");
            PlayCardInHotKernel(ref sDeck, ref coldDeck, root.Rules, scratch, "GENETIC_ALGORITHM", targetEnemySlot: -1);
            AssertExactGrowth(in sDeck, expectedIndex: 5, expectedCount: 1, expectedLongTermValue: 3, "A5a/GeneticAlgorithm-DeckVersion");

            CombatHotState sTemp = root.RootState;
            HotColdSidecar? coldTemp = root.RootCold;
            int idxTemp = FindHandCardIndex(in sTemp, root.Rules, "GENETIC_ALGORITHM");
            sTemp.Cards[idxTemp].Flags &= ~HotCardFlags.HasDeckVersion;
            PlayCardInHotKernel(ref sTemp, ref coldTemp, root.Rules, scratch, "GENETIC_ALGORITHM", targetEnemySlot: -1);
            AssertExactGrowth(in sTemp, expectedIndex: 5, expectedCount: 0, expectedLongTermValue: 0, "A5b/GeneticAlgorithm-NoDeckVersion");
        });

        // A6: TheScythe (HasDeckVersion true vs false)
        RunCheck(outcomes, SuiteAName, "A6/TheScythe", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "NECROBINDER",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA06",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Cards = [new CardInjectionSpec("THE_SCYTHE")],
                },
                enemyHpBySlot: [40]);
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);

            CombatHotState sDeck = root.RootState;
            HotColdSidecar? coldDeck = root.RootCold;
            int idxDeck = FindHandCardIndex(in sDeck, root.Rules, "THE_SCYTHE");
            Check((sDeck.Cards[idxDeck].Flags & HotCardFlags.HasDeckVersion) != 0,
                "A6/TheScythe: expected deck-injected card to have HasDeckVersion=true.");
            PlayCardInHotKernel(ref sDeck, ref coldDeck, root.Rules, scratch, "THE_SCYTHE", targetEnemySlot: 0);
            AssertExactGrowth(in sDeck, expectedIndex: 6, expectedCount: 1, expectedLongTermValue: 5, "A6a/TheScythe-DeckVersion");

            CombatHotState sTemp = root.RootState;
            HotColdSidecar? coldTemp = root.RootCold;
            int idxTemp = FindHandCardIndex(in sTemp, root.Rules, "THE_SCYTHE");
            sTemp.Cards[idxTemp].Flags &= ~HotCardFlags.HasDeckVersion;
            PlayCardInHotKernel(ref sTemp, ref coldTemp, root.Rules, scratch, "THE_SCYTHE", targetEnemySlot: 0);
            AssertExactGrowth(in sTemp, expectedIndex: 6, expectedCount: 0, expectedLongTermValue: 0, "A6b/TheScythe-NoDeckVersion");
        });

        // A7: Goopy enchantment (HasDeckVersion true vs false)
        RunCheck(outcomes, SuiteAName, "A7/Goopy", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA07",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Cards = [new CardInjectionSpec("DEFEND_IRONCLAD", EnchantmentId: "GOOPY", EnchantmentAmount: 1)],
                });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);

            CombatHotState sDeck = root.RootState;
            HotColdSidecar? coldDeck = root.RootCold;
            int idxDeck = FindHandCardIndex(in sDeck, root.Rules, "DEFEND_IRONCLAD");
            Check((sDeck.Cards[idxDeck].Flags & HotCardFlags.HasDeckVersion) != 0,
                "A7/Goopy: expected deck-injected card to have HasDeckVersion=true.");
            Check(sDeck.Cards[idxDeck].EnchId != 0,
                "A7/Goopy: expected DEFEND_IRONCLAD to carry GOOPY enchantment.");
            PlayCardInHotKernel(ref sDeck, ref coldDeck, root.Rules, scratch, "DEFEND_IRONCLAD", targetEnemySlot: -1);
            AssertExactGrowth(in sDeck, expectedIndex: 7, expectedCount: 1, expectedLongTermValue: 1, "A7a/Goopy-DeckVersion");

            CombatHotState sTemp = root.RootState;
            HotColdSidecar? coldTemp = root.RootCold;
            int idxTemp = FindHandCardIndex(in sTemp, root.Rules, "DEFEND_IRONCLAD");
            sTemp.Cards[idxTemp].Flags &= ~HotCardFlags.HasDeckVersion;
            PlayCardInHotKernel(ref sTemp, ref coldTemp, root.Rules, scratch, "DEFEND_IRONCLAD", targetEnemySlot: -1);
            AssertExactGrowth(in sTemp, expectedIndex: 7, expectedCount: 0, expectedLongTermValue: 0, "A7b/Goopy-NoDeckVersion");
        });

        // A8: ForbiddenGrimoire x2 plays -> Growth[8] == 2, LongTermResourceValue == 40
        RunCheck(outcomes, SuiteAName, "A8/ForbiddenGrimoire-x2", () =>
        {
            HotExecScratch scratch = new();
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "NECROBINDER",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA08",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    ExtraEnergy = 4,
                    Cards = [new CardInjectionSpec("FORBIDDEN_GRIMOIRE"), new CardInjectionSpec("FORBIDDEN_GRIMOIRE")],
                });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;

            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "FORBIDDEN_GRIMOIRE", targetEnemySlot: -1);
            PlayCardInHotKernel(ref s, ref cold, root.Rules, scratch, "FORBIDDEN_GRIMOIRE", targetEnemySlot: -1);
            AssertExactGrowth(in s, expectedIndex: 8, expectedCount: 2, expectedLongTermValue: 40, "A8/ForbiddenGrimoire-x2");
        });

        // A9: MadScience (Improvement rider; MadScienceUpgradeCapacity = 0 vs 1)
        RunCheck(outcomes, SuiteAName, "A9/MadScience", () =>
        {
            HotExecScratch scratch = new();

            // A9a: only upgraded card in Deck -> MadScienceUpgradeCapacity == 0 -> Growth[9] == 0
            CombatState cap0Combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA09A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Cards = [new CardInjectionSpec("MAD_SCIENCE", UpgradeLevel: 1)],
                });
            ConfigureMadScienceImprovement(cap0Combat);
            HotRootBundle cap0Root = HotRootBuilder.BuildFromLive(cap0Combat);
            Check(cap0Root.Rules.MadScienceUpgradeCapacity == 0,
                $"A9a/MadScience-Cap0: expected MadScienceUpgradeCapacity=0, got {cap0Root.Rules.MadScienceUpgradeCapacity}.");
            CombatHotState sCap0 = cap0Root.RootState;
            HotColdSidecar? coldCap0 = cap0Root.RootCold;
            PlayCardInHotKernel(ref sCap0, ref coldCap0, cap0Root.Rules, scratch, "MAD_SCIENCE", targetEnemySlot: -1);
            AssertExactGrowth(in sCap0, expectedIndex: 9, expectedCount: 0, expectedLongTermValue: 0, "A9a/MadScience-Cap0");

            // A9b: 1 un-upgraded card in Deck -> MadScienceUpgradeCapacity == 1 -> Growth[9] == 1, LTV == 20
            CombatState cap1Combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA09B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Cards =
                    [
                        new CardInjectionSpec("MAD_SCIENCE", UpgradeLevel: 1),
                        new CardInjectionSpec("STRIKE_IRONCLAD", UpgradeLevel: 0),
                    ],
                });
            ConfigureMadScienceImprovement(cap1Combat);
            HotRootBundle cap1Root = HotRootBuilder.BuildFromLive(cap1Combat);
            Check(cap1Root.Rules.MadScienceUpgradeCapacity == 1,
                $"A9b/MadScience-Cap1: expected MadScienceUpgradeCapacity=1, got {cap1Root.Rules.MadScienceUpgradeCapacity}.");
            CombatHotState sCap1 = cap1Root.RootState;
            HotColdSidecar? coldCap1 = cap1Root.RootCold;
            PlayCardInHotKernel(ref sCap1, ref coldCap1, cap1Root.Rules, scratch, "MAD_SCIENCE", targetEnemySlot: -1);
            AssertExactGrowth(in sCap1, expectedIndex: 9, expectedCount: 1, expectedLongTermValue: 20, "A9b/MadScience-Cap1");
        });

        // A10: ShowOff (normal kill -> Growth[10] == 1 / LTV == 3; Reattach reviving kill -> Growth[10] == 0 / LTV == 0)
        RunCheck(outcomes, SuiteAName, "A10/ShowOff", () =>
        {
            HotExecScratch scratch = new();

            // A10a: normal Fatal kill
            CombatState normalCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "FOOL",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATA10A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    ExtraEnergy = 1,
                    Cards = [new CardInjectionSpec("SHOW_OFF"), new CardInjectionSpec("FOOLISH_SHOT")],
                },
                enemyHpBySlot: [5]);
            HotRootBundle normalRoot = HotRootBuilder.BuildFromLive(normalCombat);
            CombatHotState sNormal = normalRoot.RootState;
            HotColdSidecar? coldNormal = normalRoot.RootCold;
            PlayCardInHotKernel(ref sNormal, ref coldNormal, normalRoot.Rules, scratch, "SHOW_OFF", targetEnemySlot: -1);
            PlayCardInHotKernel(ref sNormal, ref coldNormal, normalRoot.Rules, scratch, "FOOLISH_SHOT", targetEnemySlot: 0);
            AssertExactGrowth(in sNormal, expectedIndex: 10, expectedCount: 1, expectedLongTermValue: 3, "A10a/ShowOff-NormalKill");
            Check(sNormal.ShowOffRewards == 3,
                $"A10a/ShowOff-NormalKill: expected ShowOffRewards=3, got {sNormal.ShowOffRewards}.");

            // A10b: DecimillipedeElite segment kill with living Reattach teammates -> reviving kill (non-Fatal) -> 0
            CombatState reattachCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "FOOL",
                    EncounterId = "DECIMILLIPEDE_ELITE",
                    Seed = "STRATA10B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    ExtraEnergy = 1,
                    Cards = [new CardInjectionSpec("SHOW_OFF"), new CardInjectionSpec("FOOLISH_SHOT")],
                },
                enemyHpBySlot: [5]);
            Check(reattachCombat.Enemies.Count >= 2,
                $"A10b/ShowOff-Reattach: expected >=2 Decimillipede segments, got {reattachCombat.Enemies.Count}.");
            HotRootBundle reattachRoot = HotRootBuilder.BuildFromLive(reattachCombat);
            CombatHotState sRevive = reattachRoot.RootState;
            HotColdSidecar? coldRevive = reattachRoot.RootCold;
            PlayCardInHotKernel(ref sRevive, ref coldRevive, reattachRoot.Rules, scratch, "SHOW_OFF", targetEnemySlot: -1);
            PlayCardInHotKernel(ref sRevive, ref coldRevive, reattachRoot.Rules, scratch, "FOOLISH_SHOT", targetEnemySlot: 0);
            AssertExactGrowth(in sRevive, expectedIndex: 10, expectedCount: 0, expectedLongTermValue: 0, "A10b/ShowOff-ReattachRevive");
            Check(sRevive.ShowOffRewards == 0,
                $"A10b/ShowOff-ReattachRevive: expected ShowOffRewards=0, got {sRevive.ShowOffRewards}.");
        });
    }

    // =========================================================================
    // Suite B: HotSearch Out-of-Combat Growth End-to-End
    // =========================================================================

    private static void RunSuiteB_HotSearchGrowthEndToEnd(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        // B1: Stage-1 0-HP non-growth Turn-1 lethal (depth 1 Bludgeon) vs depth-2 growth lethal
        //     with 0 potions on belt -> MUST NOT early-exit on 0-growth win; MUST materialize GrowthRewards.Total > 0.
        GrowthValues activeGrowthBudgets = new(HandOfGreed: 15, Feed: 15, Alchemize: 15, Royalties: 15);

        // B1a: Feed
        RunCheck(outcomes, SuiteBName, "B1a/Feed-NoEarlyExit", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB1A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("FEED"),
                    ],
                },
                enemyHpBySlot: [12]);

            SolverResult result = SolveWithPolicy(combat, growthBudgets: activeGrowthBudgets, stopAtZeroLoss: true);
            AssertVictory(result, "B1a/Feed-NoEarlyExit");
            Check(result.Snapshot.GrowthRewards.Feed == 1 && result.Snapshot.GrowthRewards.Total > 0,
                $"B1a/Feed-NoEarlyExit: expected Feed growth > 0, got {result.Snapshot.GrowthRewards}, actions=[{FormatActions(result)}].");
        });

        // B1b: HandOfGreed
        RunCheck(outcomes, SuiteBName, "B1b/HandOfGreed-NoEarlyExit", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB1B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    ExtraEnergy = 1,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("HAND_OF_GREED"),
                    ],
                },
                enemyHpBySlot: [25]);

            SolverResult result = SolveWithPolicy(combat, growthBudgets: activeGrowthBudgets, stopAtZeroLoss: true);
            AssertVictory(result, "B1b/HandOfGreed-NoEarlyExit");
            Check(result.Snapshot.GrowthRewards.HandOfGreed == 1
                && result.Snapshot.GrowthRewards.Total > 0
                && result.Snapshot.LongTermResourceValue == 20,
                $"B1b/HandOfGreed-NoEarlyExit: expected HandOfGreed=1 & LTV=20, got {result.Snapshot.GrowthRewards}, LTV={result.Snapshot.LongTermResourceValue}, actions=[{FormatActions(result)}].");
        });

        // B1c: Alchemize (0 potions on belt, open slots)
        RunCheck(outcomes, SuiteBName, "B1c/Alchemize-NoEarlyExit", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "SILENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB1C",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 60,
                    ExtraEnergy = 1,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("ALCHEMIZE"),
                    ],
                },
                enemyHpBySlot: [20]);

            SolverResult result = SolveWithPolicy(combat, growthBudgets: activeGrowthBudgets, stopAtZeroLoss: true);
            AssertVictory(result, "B1c/Alchemize-NoEarlyExit");
            Check(result.Snapshot.GrowthRewards.Alchemize == 1 && result.Snapshot.GrowthRewards.Total > 0,
                $"B1c/Alchemize-NoEarlyExit: expected Alchemize=1 & Total>0, got {result.Snapshot.GrowthRewards}, actions=[{FormatActions(result)}].");
        });

        // B1d: Royalties (0 potions on belt)
        RunCheck(outcomes, SuiteBName, "B1d/Royalties-NoEarlyExit", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "REGENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB1D",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 75,
                    PlayerHp = 65,
                    ExtraEnergy = 1,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("ROYALTIES"),
                    ],
                },
                enemyHpBySlot: [20]);

            SolverResult result = SolveWithPolicy(combat, growthBudgets: activeGrowthBudgets, stopAtZeroLoss: true);
            AssertVictory(result, "B1d/Royalties-NoEarlyExit");
            Check(result.Snapshot.GrowthRewards.Royalties == 1
                && result.Snapshot.GrowthRewards.Total > 0
                && result.Snapshot.LongTermResourceValue == 30,
                $"B1d/Royalties-NoEarlyExit: expected Royalties=1 & LTV=30, got {result.Snapshot.GrowthRewards}, LTV={result.Snapshot.LongTermResourceValue}, actions=[{FormatActions(result)}].");
        });

        // B2: Feed with GrowthBudgets.Feed = 0 vs taking 5 HP damage -> MUST NOT trade 5 HP for Feed
        //     (+ positive control with Feed budget = 10 to prove the 5-HP Feed route exists and is selectable when budgeted).
        RunCheck(outcomes, SuiteBName, "B2/Feed-ZeroBudget", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB2",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    // AcidGoop base 4 + 1 Strength = exact 5 damage on Turn 1; Turn 2 is Inhale (0 damage).
                    InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 1, OnPlayer: false, EnemyIndex: 0)],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("STRIKE_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("FEED"),
                    ],
                },
                enemyHpBySlot: [25]);

            // Budget = 0: taking 5 HP for Feed (+3 MaxHp/+3 Hp -> net -2 HP) MUST lose to 0-HP Turn-1 Bludgeon kill.
            SolverResult zeroBudgetResult = SolveWithPolicy(
                combat,
                growthBudgets: new GrowthValues(Feed: 0),
                stopAtZeroLoss: true);
            AssertVictory(zeroBudgetResult, "B2/Feed-ZeroBudget");
            Check(zeroBudgetResult.Snapshot.GrowthRewards.Feed == 0
                && zeroBudgetResult.Snapshot.CumulativePlayerHpLost == 0,
                $"B2/Feed-ZeroBudget: MUST NOT trade 5 HP for Feed when GrowthBudgets.Feed=0; got Feed={zeroBudgetResult.Snapshot.GrowthRewards.Feed}, HpLost={zeroBudgetResult.Snapshot.CumulativePlayerHpLost}, actions=[{FormatActions(zeroBudgetResult)}].");

            // Control with Budget = 10: confirms the 5-HP Feed route is genuinely reachable and picked when budgeted.
            SolverResult fundedResult = SolveWithPolicy(
                combat,
                growthBudgets: new GrowthValues(Feed: 10),
                stopAtZeroLoss: true);
            AssertVictory(fundedResult, "B2/Feed-FundedControl");
            Check(fundedResult.Snapshot.GrowthRewards.Feed == 1,
                $"B2/Feed-FundedControl: expected Feed=1 when GrowthBudgets.Feed=10, got {fundedResult.Snapshot.GrowthRewards}, actions=[{FormatActions(fundedResult)}].");
        });

        // B3: IgnoreLongTermRewards = true (even with BurningBlood healing covering the 5 HP damage!)
        //     -> MUST NOT pay extra HP/turns for growth, and GrowthRewards.Total == 0 && LongTermResourceValue == 0.
        RunCheck(outcomes, SuiteBName, "B3/IgnoreLongTermRewards", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATB3",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["BURNING_BLOOD"],
                    PlayerMaxHp = 80,
                    PlayerHp = 80,
                    PotionSlotCount = 2,
                    Potions = [],
                    // Turn 1 AcidGoop deals 5 damage (covered by BurningBlood +6 heal after victory).
                    InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 1, OnPlayer: false, EnemyIndex: 0)],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("HAND_OF_GREED"),
                    ],
                },
                enemyHpBySlot: [30]);

            // Control with IgnoreLongTermRewards = false: BurningBlood absorbs the 5 HP so solver takes Turn 2 HandOfGreed.
            SolverResult enabledResult = SolveWithPolicy(
                combat,
                growthBudgets: new GrowthValues(HandOfGreed: 15),
                ignoreLongTermRewards: false,
                stopAtZeroLoss: true);
            AssertVictory(enabledResult, "B3/IgnoreLongTerm-ControlEnabled");
            Check(enabledResult.Snapshot.GrowthRewards.HandOfGreed == 1 && enabledResult.CombatEndedTurn == 2,
                $"B3/IgnoreLongTerm-ControlEnabled: expected Turn-2 HandOfGreed kill with BurningBlood, got turn={enabledResult.CombatEndedTurn}, growth={enabledResult.Snapshot.GrowthRewards}, actions=[{FormatActions(enabledResult)}].");

            // Target check: IgnoreLongTermRewards = true -> fast Turn-1 0-HP Bludgeon kill, zero materialized growth/LTV.
            SolverResult ignoredResult = SolveWithPolicy(
                combat,
                growthBudgets: new GrowthValues(HandOfGreed: 15),
                ignoreLongTermRewards: true,
                stopAtZeroLoss: true);
            AssertVictory(ignoredResult, "B3/IgnoreLongTerm-True");
            Check(ignoredResult.CombatEndedTurn == 1
                && ignoredResult.Snapshot.CumulativePlayerHpLost == 0
                && ignoredResult.Snapshot.GrowthRewards.Total == 0
                && ignoredResult.Snapshot.LongTermResourceValue == 0,
                $"B3/IgnoreLongTerm-True: expected Turn-1 0-HP kill with Growth=0 & LTV=0, got turn={ignoredResult.CombatEndedTurn}, hpLost={ignoredResult.Snapshot.CumulativePlayerHpLost}, growth={ignoredResult.Snapshot.GrowthRewards}, LTV={ignoredResult.Snapshot.LongTermResourceValue}, actions=[{FormatActions(ignoredResult)}].");
        });
    }

    // =========================================================================
    // Suite C: HotSearch Relic Counter ("卡遗物") End-to-End
    // =========================================================================

    private static void RunSuiteC_HotSearchRelicCountersEndToEnd(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        // C1a: Attack counter relic (Nunchaku starting at 8, target 9..9)
        //      Greedy 0-HP 2-Attack kill (Strike + Strike -> 10/0) vs 1-Attack aligned kill (Hemokinesis -2 HP -> 9).
        RunCheck(outcomes, SuiteCName, "C1a/Nunchaku-Aligned", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC1A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["NUNCHAKU"],
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("HEMOKINESIS"),
                    ],
                },
                enemyHpBySlot: [12]);

            Player player = LocalContext.GetMe(combat)!;
            Nunchaku nunchaku = player.Relics.OfType<Nunchaku>().Single();
            nunchaku.AttacksPlayed = 8;

            // Control: with relic strategy disabled, greedy 0-HP Strike+Strike wins.
            SolverResult control = SolveWithPolicy(combat, relicStrategyEnabled: false, stopAtZeroLoss: true);
            AssertVictory(control, "C1a/Nunchaku-ControlDisabled");
            Check(control.Snapshot.CumulativePlayerHpLost == 0,
                $"C1a/Nunchaku-ControlDisabled: expected 0-HP greedy kill, got HpLost={control.Snapshot.CumulativePlayerHpLost}, actions=[{FormatActions(control)}].");

            // Enabled: target 9..9 with HpAllowance=10 -> MUST pick 1-Attack aligned Hemokinesis route.
            RelicCounterRule[] rules = [new RelicCounterRule(RelicCounterId.Nunchaku, Enabled: true, Minimum: 9, Maximum: 9, HpAllowance: 10, Priority: 1)];
            SolverResult aligned = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: rules, stopAtZeroLoss: true);
            AssertVictory(aligned, "C1a/Nunchaku-Aligned");
            ulong expectedBit = 1UL << (int)RelicCounterId.Nunchaku;
            Check((aligned.Snapshot.RelicCounters.SatisfiedMask & expectedBit) != 0
                && aligned.Snapshot.RelicCounters.Value(RelicCounterId.Nunchaku) == 9
                && aligned.Snapshot.RelicCounters.HpCredit == 10,
                $"C1a/Nunchaku-Aligned: expected SatisfiedMask bit & value=9 & HpCredit=10, got mask=0x{aligned.Snapshot.RelicCounters.SatisfiedMask:X}, val={aligned.Snapshot.RelicCounters.Value(RelicCounterId.Nunchaku)}, hpCredit={aligned.Snapshot.RelicCounters.HpCredit}, actions=[{FormatActions(aligned)}].");

            string? uiSummary = SolverStrategyOutcomeText.Format(
                aligned.Snapshot.RelicCounters, aligned.Snapshot.GrowthRewards, victory: true);
            Check(!string.IsNullOrWhiteSpace(uiSummary) && uiSummary.Contains("9", StringComparison.Ordinal),
                $"C1a/Nunchaku-Aligned: expected non-empty UI summary containing '9', got '{uiSummary ?? "<null>"}'.");
        });

        // C1b: Attack counter relic (PenNib starting at 8, target 9..9)
        RunCheck(outcomes, SuiteCName, "C1b/PenNib-Aligned", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC1B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["PEN_NIB"],
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("HEMOKINESIS"),
                    ],
                },
                enemyHpBySlot: [12]);

            Player player = LocalContext.GetMe(combat)!;
            PenNib penNib = player.Relics.OfType<PenNib>().Single();
            for (int i = 0; i < 8; i++)
                penNib.NotifyAttackPlayed();

            RelicCounterRule[] rules = [new RelicCounterRule(RelicCounterId.PenNib, Enabled: true, Minimum: 9, Maximum: 9, HpAllowance: 10, Priority: 1)];
            SolverResult aligned = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: rules, stopAtZeroLoss: true);
            AssertVictory(aligned, "C1b/PenNib-Aligned");
            ulong expectedBit = 1UL << (int)RelicCounterId.PenNib;
            Check((aligned.Snapshot.RelicCounters.SatisfiedMask & expectedBit) != 0
                && aligned.Snapshot.RelicCounters.Value(RelicCounterId.PenNib) == 9
                && aligned.Snapshot.RelicCounters.HpCredit == 10,
                $"C1b/PenNib-Aligned: expected SatisfiedMask bit & value=9 & HpCredit=10, got mask=0x{aligned.Snapshot.RelicCounters.SatisfiedMask:X}, val={aligned.Snapshot.RelicCounters.Value(RelicCounterId.PenNib)}, hpCredit={aligned.Snapshot.RelicCounters.HpCredit}, actions=[{FormatActions(aligned)}].");

            string? uiSummary = SolverStrategyOutcomeText.Format(
                aligned.Snapshot.RelicCounters, aligned.Snapshot.GrowthRewards, victory: true);
            Check(!string.IsNullOrWhiteSpace(uiSummary) && uiSummary.Contains("9", StringComparison.Ordinal),
                $"C1b/PenNib-Aligned: expected non-empty UI summary containing '9', got '{uiSummary ?? "<null>"}'.");
        });

        // C2: TurnTick relic (HappyFlower starting at 1, target 2..2)
        //     Greedy Turn-1 0-HP kill (counter=1) vs safe-block Turn-1->Turn-2 stall (counter=2, 0 HP lost).
        RunCheck(outcomes, SuiteCName, "C2/HappyFlower-StallTurn2", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC2",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["HAPPY_FLOWER"],
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                        new CardInjectionSpec("DEFEND_IRONCLAD"),
                    ],
                },
                enemyHpBySlot: [6]);

            Player player = LocalContext.GetMe(combat)!;
            HappyFlower flower = player.Relics.OfType<HappyFlower>().Single();
            flower.TurnsSeen = 1;

            RelicCounterRule[] rules = [new RelicCounterRule(RelicCounterId.HappyFlower, Enabled: true, Minimum: 2, Maximum: 2, HpAllowance: 8, Priority: 1)];
            SolverResult aligned = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: rules, stopAtZeroLoss: true);
            AssertVictory(aligned, "C2/HappyFlower-StallTurn2");
            ulong expectedBit = 1UL << (int)RelicCounterId.HappyFlower;
            Check(aligned.CombatEndedTurn == 2
                && aligned.Snapshot.CumulativePlayerHpLost == 0
                && (aligned.Snapshot.RelicCounters.SatisfiedMask & expectedBit) != 0
                && aligned.Snapshot.RelicCounters.Value(RelicCounterId.HappyFlower) == 2
                && aligned.Snapshot.RelicCounters.HpCredit == 8,
                $"C2/HappyFlower-StallTurn2: expected Turn-2 0-HP aligned kill (val=2, HpCredit=8), got turn={aligned.CombatEndedTurn}, hpLost={aligned.Snapshot.CumulativePlayerHpLost}, mask=0x{aligned.Snapshot.RelicCounters.SatisfiedMask:X}, val={aligned.Snapshot.RelicCounters.Value(RelicCounterId.HappyFlower)}, hpCredit={aligned.Snapshot.RelicCounters.HpCredit}, actions=[{FormatActions(aligned)}].");

            string? uiSummary = SolverStrategyOutcomeText.Format(
                aligned.Snapshot.RelicCounters, aligned.Snapshot.GrowthRewards, victory: true);
            Check(!string.IsNullOrWhiteSpace(uiSummary) && uiSummary.Contains("2", StringComparison.Ordinal),
                $"C2/HappyFlower-StallTurn2: expected non-empty UI summary containing '2', got '{uiSummary ?? "<null>"}'.");
        });

        // C3: MeatOnTheBone wounded threshold (<= 50% MaxHp triggers +12 post-combat heal)
        RelicCounterRule[] meatRules =
            [new RelicCounterRule(RelicCounterId.MeatOnTheBone, Enabled: true, Minimum: 1, Maximum: 1, HpAllowance: 12, Priority: 1)];
        ulong meatBit = 1UL << (int)RelicCounterId.MeatOnTheBone;

        // C3a: Net-positive HP selling (41/80 -> sell 2 HP via Hemokinesis -> 39/80 <= 40 -> +12 heal = 51/80, net +10 HP).
        //      MUST prefer wounded route with HealingHpCredit == 12 while StrategyGoalHpCredit == 0 (HpCredit excludes MeatOnTheBone).
        RunCheck(outcomes, SuiteCName, "C3a/MeatOnTheBone-NetPositive", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC3A",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["MEAT_ON_THE_BONE"],
                    PlayerMaxHp = 80,
                    PlayerHp = 41,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("HEMOKINESIS"),
                    ],
                },
                enemyHpBySlot: [12]);

            SolverResult result = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: meatRules, stopAtZeroLoss: true);
            AssertVictory(result, "C3a/MeatOnTheBone-NetPositive");
            Check(result.Snapshot.PlayerHp == 39
                && (result.Snapshot.RelicCounters.SatisfiedMask & meatBit) != 0
                && result.Snapshot.RelicCounters.HealingHpCredit == 12
                && result.Snapshot.RelicCounters.HpCredit == 0
                && result.Snapshot.StrategyGoalHpCredit == 0
                && result.Snapshot.StrategicHpCredit == 12
                && result.PostCombatRelicHeal == 12,
                $"C3a/MeatOnTheBone-NetPositive: expected PlayerHp=39, HealingHpCredit=12, HpCredit=0, StrategyGoalHpCredit=0, PostCombatRelicHeal=12; got hp={result.Snapshot.PlayerHp}, mask=0x{result.Snapshot.RelicCounters.SatisfiedMask:X}, healCredit={result.Snapshot.RelicCounters.HealingHpCredit}, hpCredit={result.Snapshot.RelicCounters.HpCredit}, goalCredit={result.Snapshot.StrategyGoalHpCredit}, postHeal={result.PostCombatRelicHeal}, actions=[{FormatActions(result)}].");
        });

        // C3b: Break-even HP selling (52/80 -> Offering + Offering loses 12 HP -> 40/80 + 12 heal = 52/80)
        //      MUST NOT beat keeping 52/80 with 0 raw HP loss!
        RunCheck(outcomes, SuiteCName, "C3b/MeatOnTheBone-BreakEven", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC3B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["MEAT_ON_THE_BONE"],
                    PlayerMaxHp = 80,
                    PlayerHp = 52,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("OFFERING"),
                        new CardInjectionSpec("OFFERING"),
                    ],
                },
                enemyHpBySlot: [12]);

            SolverResult result = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: meatRules, stopAtZeroLoss: true);
            AssertVictory(result, "C3b/MeatOnTheBone-BreakEven");
            Check(result.Snapshot.PlayerHp == 52
                && result.Snapshot.CumulativePlayerHpLost == 0
                && result.Snapshot.RelicCounters.HealingHpCredit == 0
                && result.Snapshot.RelicCounters.SatisfiedMask == 0,
                $"C3b/MeatOnTheBone-BreakEven: break-even 12-HP sell MUST NOT beat keeping 52/80; got hp={result.Snapshot.PlayerHp}, hpLost={result.Snapshot.CumulativePlayerHpLost}, healCredit={result.Snapshot.RelicCounters.HealingHpCredit}, mask=0x{result.Snapshot.RelicCounters.SatisfiedMask:X}, actions=[{FormatActions(result)}].");
        });

        // C3c: Net-loss HP selling (53/80 -> Offering + Offering + Hemokinesis loses 14 HP -> 39/80 + 12 = 51/80, net -2 HP)
        //      MUST NOT beat keeping 53/80!
        RunCheck(outcomes, SuiteCName, "C3c/MeatOnTheBone-NetLoss", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATC3C",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    Relics = ["MEAT_ON_THE_BONE"],
                    PlayerMaxHp = 80,
                    PlayerHp = 53,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("OFFERING"),
                        new CardInjectionSpec("OFFERING"),
                        new CardInjectionSpec("HEMOKINESIS"),
                    ],
                },
                enemyHpBySlot: [12]);

            SolverResult result = SolveWithPolicy(combat, relicStrategyEnabled: true, relicCounterRules: meatRules, stopAtZeroLoss: true);
            AssertVictory(result, "C3c/MeatOnTheBone-NetLoss");
            Check(result.Snapshot.PlayerHp == 53
                && result.Snapshot.CumulativePlayerHpLost == 0
                && result.Snapshot.RelicCounters.HealingHpCredit == 0
                && result.Snapshot.RelicCounters.SatisfiedMask == 0,
                $"C3c/MeatOnTheBone-NetLoss: net-loss 14-HP sell MUST NOT beat keeping 53/80; got hp={result.Snapshot.PlayerHp}, hpLost={result.Snapshot.CumulativePlayerHpLost}, healCredit={result.Snapshot.RelicCounters.HealingHpCredit}, mask=0x{result.Snapshot.RelicCounters.SatisfiedMask:X}, actions=[{FormatActions(result)}].");
        });
    }

    // =========================================================================
    // Suite D: BrightestFlameMaxHpLossLimit End-to-End
    // =========================================================================

    private static void RunSuiteD_BrightestFlameLimitEndToEnd(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        static CombatState CreateBrightestFlameCombat(MainLoopContext loop)
            => StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATD1",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 70,
                    PotionSlotCount = 2,
                    Potions = [],
                    // AcidGoop base 4 + 10 Strength = 14 damage on Turn 1 -> huge incentive to play BrightestFlame when allowed.
                    InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 10, OnPlayer: false, EnemyIndex: 0)],
                    Cards =
                    [
                        new CardInjectionSpec("BRIGHTEST_FLAME"),
                        new CardInjectionSpec("BASH"),
                        new CardInjectionSpec("BLUDGEON"),
                    ],
                },
                enemyHpBySlot: [40]);

        // D1: Control: Unlimited (null) -> MUST play BrightestFlame for Turn-1 0-HP lethal (-2 MaxHp beats -14 HP).
        RunCheck(outcomes, SuiteDName, "D1/BrightestFlame-ControlUnlimited", () =>
        {
            CombatState combat = CreateBrightestFlameCombat(loop);
            SolverResult unlimitedResult = SolveWithPolicy(combat, brightestFlameLimit: null, stopAtZeroLoss: true);
            AssertVictory(unlimitedResult, "D1/BrightestFlame-ControlUnlimited");
            Check(unlimitedResult.BestNode.Actions.Any(static a => a.Kind == PlanActionKind.PlayCard && a.CardId == "BRIGHTEST_FLAME")
                && unlimitedResult.CombatEndedTurn == 1
                && unlimitedResult.Snapshot.PlayerMaxHp == 78,
                $"D1/BrightestFlame-ControlUnlimited: expected BrightestFlame played on Turn 1 (MaxHp=78), got turn={unlimitedResult.CombatEndedTurn}, maxHp={unlimitedResult.Snapshot.PlayerMaxHp}, actions=[{FormatActions(unlimitedResult)}].");
        });

        // D2: Enforced: BrightestFlameMaxHpLossLimit = 0 -> returned plan MUST NEVER play BrightestFlame.
        RunCheck(outcomes, SuiteDName, "D2/BrightestFlame-LimitZero", () =>
        {
            CombatState combat = CreateBrightestFlameCombat(loop);
            SolverResult blockedResult = SolveWithPolicy(combat, brightestFlameLimit: 0, stopAtZeroLoss: true);
            AssertVictory(blockedResult, "D2/BrightestFlame-LimitZero");
            Check(!blockedResult.BestNode.Actions.Any(static a => a.Kind == PlanActionKind.PlayCard && a.CardId == "BRIGHTEST_FLAME")
                && blockedResult.Snapshot.PlayerMaxHp == 80,
                $"D2/BrightestFlame-LimitZero: BrightestFlame MUST NEVER be played when BrightestFlameMaxHpLossLimit=0; got maxHp={blockedResult.Snapshot.PlayerMaxHp}, actions=[{FormatActions(blockedResult)}].");
        });
    }

    // =========================================================================
    // Suite E: Theft Encounter Preservation End-to-End
    // =========================================================================

    private static void RunSuiteE_TheftEncounterPreservationEndToEnd(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        static CombatState CreateHopperTradeoffCombat(MainLoopContext loop, int playerHp, int hopperHp, string seed)
            => StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "THIEVING_HOPPER_WEAK",
                    Seed = seed,
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = playerHp,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                    ],
                },
                enemyHpBySlot: [hopperHp]);

        // E0: ThievingHopper (PreserveResources) — passive blocking takes 0 HP and lets Hopper escape with
        // a stolen card, while attacking aggressively takes non-lethal HP loss and kills Hopper before escape.
        // Solver MUST kill Hopper (OutstandingStolen == 0, !ForfeitsGold) and produce identical action
        // sequence & outcome under DOP=1 and DOP=4!
        RunCheck(outcomes, SuiteEName, "E0/ThievingHopper-PreserveResources-Kills", () =>
        {
            CombatState combat = CreateHopperTradeoffCombat(loop, playerHp: 60, hopperHp: 79, seed: "STRATE00");
            Check(TheftEncounterStrategy.IsApplicable(combat),
                "E0: ThievingHopper encounter must be recognized by TheftEncounterStrategy.");

            SolverResult resultDop1 = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true,
                maxDegreeOfParallelism: 1);
            AssertVictory(resultDop1, "E0/ThievingHopper-PreserveResources-Kills(DOP=1)");
            Check(resultDop1.OutstandingStolenResource == 0
                && !resultDop1.Snapshot.ForfeitsEncounterGold
                && resultDop1.Snapshot.PlayerHp > 0
                && resultDop1.Snapshot.CumulativePlayerHpLost > 0,
                $"E0(DOP=1): expected non-lethal kill of ThievingHopper with 0 stolen cards (trading HP > 0); got stolen={resultDop1.OutstandingStolenResource}, forfeits={resultDop1.Snapshot.ForfeitsEncounterGold}, hp={resultDop1.Snapshot.PlayerHp}, hpLost={resultDop1.Snapshot.CumulativePlayerHpLost}, turn={resultDop1.CombatEndedTurn}, actions=[{FormatActions(resultDop1)}].");

            SolverResult resultDop4 = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true,
                maxDegreeOfParallelism: 4);
            AssertVictory(resultDop4, "E0/ThievingHopper-PreserveResources-Kills(DOP=4)");
            string actionsDop1 = FormatActions(resultDop1);
            string actionsDop4 = FormatActions(resultDop4);
            Check(string.Equals(actionsDop1, actionsDop4, StringComparison.Ordinal)
                && resultDop4.Snapshot.PlayerHp == resultDop1.Snapshot.PlayerHp
                && resultDop4.Snapshot.CumulativePlayerHpLost == resultDop1.Snapshot.CumulativePlayerHpLost
                && resultDop4.OutstandingStolenResource == resultDop1.OutstandingStolenResource
                && resultDop4.Snapshot.ForfeitsEncounterGold == resultDop1.Snapshot.ForfeitsEncounterGold
                && resultDop4.CombatEndedTurn == resultDop1.CombatEndedTurn,
                $"E0: DOP=1 vs DOP=4 determinism mismatch! DOP1=(hp={resultDop1.Snapshot.PlayerHp}, hpLost={resultDop1.Snapshot.CumulativePlayerHpLost}, stolen={resultDop1.OutstandingStolenResource}, forfeits={resultDop1.Snapshot.ForfeitsEncounterGold}, turn={resultDop1.CombatEndedTurn}, actions=[{actionsDop1}]) vs DOP4=(hp={resultDop4.Snapshot.PlayerHp}, hpLost={resultDop4.Snapshot.CumulativePlayerHpLost}, stolen={resultDop4.OutstandingStolenResource}, forfeits={resultDop4.Snapshot.ForfeitsEncounterGold}, turn={resultDop4.CombatEndedTurn}, actions=[{actionsDop4}]).");
        });

        // E1: ThievingHopper (PreserveResources, lethal check) — attacking is lethal (12 HP < 17/21/14 dmg),
        // while blocking lets player survive and lets Hopper escape. Solver MUST survive rather than die.
        RunCheck(outcomes, SuiteEName, "E1/ThievingHopper-PreserveResources-LethalSurvives", () =>
        {
            CombatState combat = CreateHopperTradeoffCombat(loop, playerHp: 12, hopperHp: 79, seed: "STRATE01");
            SolverResult result = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(result, "E1/ThievingHopper-PreserveResources-LethalSurvives");
            Check(result.Snapshot.PlayerHp == 12
                && result.Snapshot.CumulativePlayerHpLost == 0
                && result.OutstandingStolenResource == 1,
                $"E1: when killing ThievingHopper is lethal, solver must survive via escape (hp=12, stolen=1); got hp={result.Snapshot.PlayerHp}, hpLost={result.Snapshot.CumulativePlayerHpLost}, stolen={result.OutstandingStolenResource}, actions=[{FormatActions(result)}].");
        });

        // E2: ThievingHopper (LetEscape) — exact same non-lethal scenario as E0 under LetEscape
        // must choose the 0-HP-loss escape route.
        RunCheck(outcomes, SuiteEName, "E2/ThievingHopper-LetEscape-MinimizesHpLoss", () =>
        {
            CombatState combat = CreateHopperTradeoffCombat(loop, playerHp: 60, hopperHp: 79, seed: "STRATE00");
            SolverResult result = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.LetEscape,
                stopAtZeroLoss: true);
            AssertVictory(result, "E2/ThievingHopper-LetEscape-MinimizesHpLoss");
            Check(result.Snapshot.PlayerHp == 60
                && result.Snapshot.CumulativePlayerHpLost == 0
                && result.OutstandingStolenResource == 1,
                $"E2: under LetEscape, solver should take 0-HP-loss escape line; got hp={result.Snapshot.PlayerHp}, hpLost={result.Snapshot.CumulativePlayerHpLost}, stolen={result.OutstandingStolenResource}, actions=[{FormatActions(result)}].");
        });

        // E3: GremlinMerc / FatGremlin (PreserveResources vs LetEscape) — must kill FatGremlin before FLEE_MOVE
        // even when doing so requires taking strictly more non-lethal HP damage than letting FatGremlin flee.
        RunCheck(outcomes, SuiteEName, "E3/GremlinMerc-FatGremlin-PreserveResources-Kills", () =>
        {
            static CombatState CreateGremlinMercTradeoffCombat(MainLoopContext l) => StartConfiguredCombat(
                l,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "GREMLIN_MERC_NORMAL",
                    Seed = "STRATE03",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 60,
                    PlayerGold = 100,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                    ],
                },
                enemyHpBySlot: [48]);

            CombatState combat = CreateGremlinMercTradeoffCombat(loop);
            Check(TheftEncounterStrategy.IsApplicable(combat),
                "E3: GremlinMercNormal encounter must be recognized by TheftEncounterStrategy.");

            SolverResult preserveRes = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(preserveRes, "E3/GremlinMerc-PreserveResources");

            SolverResult letEscapeRes = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.LetEscape,
                stopAtZeroLoss: true);
            AssertVictory(letEscapeRes, "E3/GremlinMerc-LetEscape");

            Check(preserveRes.OutstandingStolenResource == 0
                && !preserveRes.Snapshot.ForfeitsEncounterGold
                && preserveRes.Snapshot.CumulativePlayerHpLost > 0
                && preserveRes.Snapshot.CumulativePlayerHpLost > letEscapeRes.Snapshot.CumulativePlayerHpLost
                && (letEscapeRes.Snapshot.ForfeitsEncounterGold || letEscapeRes.OutstandingStolenResource > 0),
                $"E3: expected PreserveResources to trade strictly more HP (> 0) to kill FatGremlin vs LetEscape escape alternative; PreserveResources=(stolen={preserveRes.OutstandingStolenResource}, forfeits={preserveRes.Snapshot.ForfeitsEncounterGold}, hpLost={preserveRes.Snapshot.CumulativePlayerHpLost}, actions=[{FormatActions(preserveRes)}]) vs LetEscape=(stolen={letEscapeRes.OutstandingStolenResource}, forfeits={letEscapeRes.Snapshot.ForfeitsEncounterGold}, hpLost={letEscapeRes.Snapshot.CumulativePlayerHpLost}, actions=[{FormatActions(letEscapeRes)}]).");
        });

        // E4: Mid-combat Turn 2+ root re-capture — card/gold ALREADY stolen on Turn 1 must be imported by
        // HotRootBuilder (OutstandingStolenCards, OutstandingStolenGold, ThieveryPower.Aux0, split FatGremlin
        // HeistPower, and post-escape FatGremlin unreturned gold) and cleanly recovered when alive.
        RunCheck(outcomes, SuiteEName, "E4/MidCombatTurn2-ImportsStolenAndKills", () =>
        {
            // Part 1: ThievingHopper steals a card on Turn 1 -> re-capture on Turn 2.
            CombatState hopperCombat = CreateHopperTradeoffCombat(loop, playerHp: 75, hopperHp: 50, seed: "STRATE04A");
            HotCombatOutcome outcomeA = RealCombatDriver.RunRealCombatAction(loop, hopperCombat, RealCombatAction.EndTurn());
            Check(outcomeA == HotCombatOutcome.Ongoing,
                $"E4/Hopper: expected Ongoing after Turn 1 EndTurn, got {outcomeA}.");

            HotRootBundle hopperRoot = HotRootBuilder.BuildFromLive(hopperCombat);
            Check(hopperRoot.RootState.OutstandingStolenCards == 1,
                $"E4/Hopper: HotRootBuilder must import OutstandingStolenCards=1 on Turn 2; got {hopperRoot.RootState.OutstandingStolenCards}.");

            SolverResult hopperRes = SolveWithPolicy(
                hopperCombat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(hopperRes, "E4/Hopper-Turn2");
            Check(hopperRes.OutstandingStolenResource == 0 && !hopperRes.Snapshot.ForfeitsEncounterGold,
                $"E4/Hopper-Turn2: solver must kill Hopper on Turn 2+ to recover stolen card; got stolen={hopperRes.OutstandingStolenResource}, hp={hopperRes.Snapshot.PlayerHp}, actions=[{FormatActions(hopperRes)}].");

            // Part 2: GremlinMerc steals 20 gold on Turn 1 -> re-capture on Turn 2 (pre-split).
            CombatState mercCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "GREMLIN_MERC_NORMAL",
                    Seed = "STRATE04B",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 75,
                    PlayerGold = 100,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                    ],
                },
                enemyHpBySlot: [48]);

            HotCombatOutcome outcomeB = RealCombatDriver.RunRealCombatAction(loop, mercCombat, RealCombatAction.EndTurn());
            Check(outcomeB == HotCombatOutcome.Ongoing,
                $"E4/GremlinMerc: expected Ongoing after Turn 1 EndTurn, got {outcomeB}.");

            HotRootBundle mercRoot = HotRootBuilder.BuildFromLive(mercCombat);
            ushort thieveryDefId = mercRoot.Rules.GetPowerDefId(HotPowerId.ThieveryPower);
            int importedThieveryAux0 = 0;
            for (int p = 0; p < mercRoot.RootState.PowerCount; p++)
            {
                if (mercRoot.RootState.Powers[p].PowerDefId == thieveryDefId)
                    importedThieveryAux0 += mercRoot.RootState.Powers[p].Aux0;
            }
            Check(mercRoot.RootState.OutstandingStolenGold == 20 && importedThieveryAux0 == 20,
                $"E4/GremlinMerc: HotRootBuilder must import OutstandingStolenGold=20 & ThieveryPower.Aux0=20 on Turn 2; got stolenGold={mercRoot.RootState.OutstandingStolenGold}, aux0={importedThieveryAux0}.");

            SolverResult mercRes = SolveWithPolicy(
                mercCombat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(mercRes, "E4/GremlinMerc-Turn2");
            Check(mercRes.OutstandingStolenResource == 0 && !mercRes.Snapshot.ForfeitsEncounterGold,
                $"E4/GremlinMerc-Turn2: solver must recover stolen gold & kill FatGremlin on Turn 2+; got stolen={mercRes.OutstandingStolenResource}, forfeits={mercRes.Snapshot.ForfeitsEncounterGold}, actions=[{FormatActions(mercRes)}].");

            // Part 3: Turn 2+ split FatGremlin carrying HeistPower(20) — verify root capture + clean kill recovery.
            CombatState splitCombat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "GREMLIN_MERC_NORMAL",
                    Seed = "STRATE04C",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 75,
                    PlayerGold = 100,
                    PotionSlotCount = 2,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("BLUDGEON"),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                    ],
                },
                enemyHpBySlot: [30]);

            HotCombatOutcome outcomeC1 = RealCombatDriver.RunRealCombatAction(loop, splitCombat, RealCombatAction.EndTurn());
            Check(outcomeC1 == HotCombatOutcome.Ongoing,
                $"E4/SplitFatGremlin: expected Ongoing after Turn 1 EndTurn, got {outcomeC1}.");

            Player splitPlayer = LocalContext.GetMe(splitCombat)!;
            CardModel? bludgeon = splitPlayer.PlayerCombatState!.Hand.Cards.FirstOrDefault(
                static c => string.Equals(c.Id.Entry, "BLUDGEON", StringComparison.Ordinal));
            Creature? liveMerc = splitCombat.Enemies.FirstOrDefault(static e => !e.IsDead && e.Monster is GremlinMerc);
            Check(bludgeon != null && liveMerc != null,
                $"E4/SplitFatGremlin: expected BLUDGEON in Turn 2 hand and live GremlinMerc; hand=[{string.Join(",", splitPlayer.PlayerCombatState.Hand.Cards.Select(static c => c.Id.Entry))}].");

            HotCombatOutcome outcomeC2 = RealCombatDriver.RunRealCombatAction(
                loop, splitCombat, RealCombatAction.PlayCard(bludgeon!, liveMerc));
            Check(outcomeC2 == HotCombatOutcome.Ongoing,
                $"E4/SplitFatGremlin: expected Ongoing after splitting GremlinMerc, got {outcomeC2}.");

            Creature? liveFat = splitCombat.Enemies.FirstOrDefault(static e => !e.IsDead && e.Monster is FatGremlin);
            Check(liveFat != null && liveFat.GetPowerAmount<HeistPower>() == 20,
                $"E4/SplitFatGremlin: expected live FatGremlin carrying HeistPower=20 after split; fatAlive={liveFat != null}, heist={liveFat?.GetPowerAmount<HeistPower>() ?? 0}.");

            HotRootBundle splitRoot = HotRootBuilder.BuildFromLive(splitCombat);
            ushort heistDefId = splitRoot.Rules.GetPowerDefId(HotPowerId.HeistPower);
            int importedHeistAmount = 0;
            for (int p = 0; p < splitRoot.RootState.PowerCount; p++)
            {
                if (splitRoot.RootState.Powers[p].PowerDefId == heistDefId)
                    importedHeistAmount += splitRoot.RootState.Powers[p].Amount;
            }
            Check(splitRoot.RootState.OutstandingStolenGold == 20
                && importedHeistAmount == 20
                && (splitRoot.RootState.CombatFlags & HotCombatFlags.EncounterGoldForfeited) == 0,
                $"E4/SplitFatGremlin: HotRootBuilder must import OutstandingStolenGold=20, HeistPower=20, !ForfeitsGold; got stolenGold={splitRoot.RootState.OutstandingStolenGold}, heist={importedHeistAmount}, flags={splitRoot.RootState.CombatFlags}.");

            SolverResult splitRes = SolveWithPolicy(
                splitCombat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(splitRes, "E4/SplitFatGremlin-Turn2");
            Check(splitRes.OutstandingStolenResource == 0 && !splitRes.Snapshot.ForfeitsEncounterGold,
                $"E4/SplitFatGremlin-Turn2: solver must kill split FatGremlin and recover stolen gold; got stolen={splitRes.OutstandingStolenResource}, forfeits={splitRes.Snapshot.ForfeitsEncounterGold}, actions=[{FormatActions(splitRes)}].");

            // Part 4: Post-escape FatGremlin re-capture while SneakyGremlin is still alive — verify
            // HotRootBuilder preserves BOTH EncounterGoldForfeited AND OutstandingStolenGold == 20!
            for (int turnWait = 0; turnWait < 3 && !splitCombat.EscapedCreatures.Any(static c => c.Monster is FatGremlin); turnWait++)
            {
                HotCombatOutcome waitOutcome = RealCombatDriver.RunRealCombatAction(loop, splitCombat, RealCombatAction.EndTurn());
                Check(waitOutcome == HotCombatOutcome.Ongoing,
                    $"E4/EscapedFatGremlin: expected Ongoing while waiting for FatGremlin escape (step {turnWait}), got {waitOutcome}.");
            }
            Check(splitCombat.EscapedCreatures.Any(static c => c.Monster is FatGremlin)
                && splitCombat.Enemies.Any(static e => !e.IsDead),
                $"E4/EscapedFatGremlin: expected FatGremlin in EscapedCreatures with SneakyGremlin still alive; escaped={splitCombat.EscapedCreatures.Count}, aliveEnemies={splitCombat.Enemies.Count(static e => !e.IsDead)}.");

            HotRootBundle escapedRoot = HotRootBuilder.BuildFromLive(splitCombat);
            Check((escapedRoot.RootState.CombatFlags & HotCombatFlags.EncounterGoldForfeited) != 0
                && escapedRoot.RootState.OutstandingStolenGold == 20,
                $"E4/EscapedFatGremlin: HotRootBuilder must import EncounterGoldForfeited AND OutstandingStolenGold=20 after FatGremlin escapes; got stolenGold={escapedRoot.RootState.OutstandingStolenGold}, flags={escapedRoot.RootState.CombatFlags}.");
        });

        // E5: ThievingHopper (PreserveResources) — 0-potion routes can only block for 0 HP loss and let
        // Hopper escape, while spending a paid FirePotion kills Hopper -> Phase B MUST escalate and drink potion.
        RunCheck(outcomes, SuiteEName, "E5/ThievingHopper-PreserveResources-SpendsPaidPotion", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "THIEVING_HOPPER_WEAK",
                    Seed = "STRATE05",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 80,
                    PlayerHp = 60,
                    PotionSlotCount = 2,
                    Potions = ["FIRE_POTION"],
                    Cards =
                    [
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                        new CardInjectionSpec("DEFEND_IRONCLAD", UpgradeLevel: 1),
                    ],
                },
                enemyHpBySlot: [18]);

            SolverResult result = SolveWithPolicy(
                combat,
                theftPolicyOverride: SolverTheftPolicy.PreserveResources,
                stopAtZeroLoss: true);
            AssertVictory(result, "E5/ThievingHopper-PreserveResources-SpendsPaidPotion");
            Check(result.OutstandingStolenResource == 0
                && !result.Snapshot.ForfeitsEncounterGold
                && result.ExplicitPotionCount == 1,
                $"E5: Phase B must escalate and spend FirePotion to kill ThievingHopper (stolen=0, potions=1); got stolen={result.OutstandingStolenResource}, potions={result.ExplicitPotionCount}, actions=[{FormatActions(result)}].");
        });
    }

    // =========================================================================
    // Suite F: EntropicBrew & Generated Potion Policy End-to-End (1.0.7 Bug #6)
    // =========================================================================

    private static void RunSuiteF_EntropicAndGeneratedPotionPolicyEndToEnd(MainLoopContext loop, List<CheckOutcome> outcomes)
    {
        static List<string> InspectEntropicGeneratedEntries(CombatState combat, int entropicSlot, bool requirePureReptileTrinketBenefit = false)
        {
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();
            HotStepResult step = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.UsePotion(entropicSlot, -1));
            Check(step.Executed && !step.NeedsChoice,
                $"EntropicBrew probe step failed: Executed={step.Executed}, NeedsChoice={step.NeedsChoice}.");
            List<string> entries = [];
            for (int i = 0; i < s.PotionSlotCount; i++)
            {
                if ((s.CombatGeneratedPotionMask & (1 << i)) == 0)
                    continue;
                ushort defId = s.Potions[i];
                if (defId == 0 || defId >= root.Rules.Potions.Length)
                    continue;
                HotPotionDef def = root.Rules.Potions[defId];
                HotCustomPotionId pid = HotPotionPolicy.ResolvePotionId(def);
                if (!HotPotionPolicy.IsDefCombatUsable(def)
                    || PotionValuationRegistry.HasZeroCarryValue(pid, def.Rarity)
                    || def.CanHealPlayer
                    || pid is HotCustomPotionId.EntropicBrew or HotCustomPotionId.FruitJuice
                        or HotCustomPotionId.BloodPotion or HotCustomPotionId.RegenPotion or HotCustomPotionId.Ambergris)
                {
                    continue;
                }
                if (requirePureReptileTrinketBenefit)
                {
                    if (def.CanGenerateUnknown)
                        continue;
                    CombatHotState sCheck = s;
                    HotColdSidecar? cCheck = cold;
                    int target = def.Target == TargetType.AnyEnemy ? 0 : -1;
                    HotStepResult step2 = HotCombatEngine.Step(
                        ref sCheck, ref cCheck, root.Rules, scratch, HotAction.UsePotion(i, target));
                    if (!step2.Executed
                        || step2.NeedsChoice
                        || sCheck.TerminalOutcome != HotCombatOutcome.Ongoing
                        || sCheck.Player.CurrentHp != s.Player.CurrentHp
                        || sCheck.Player.MaxHp != s.Player.MaxHp
                        || sCheck.Player.Block != s.Player.Block
                        || sCheck.Enemies[0].Vital.CurrentHp != s.Enemies[0].Vital.CurrentHp
                        || HotCombatEngine.GetPowerAmountById(in sCheck, root.Rules, 0, HotPowerId.StrengthPower) != 6)
                    {
                        continue;
                    }
                }
                entries.Add(def.Entry);
            }
            return entries;
        }

        // F1: Forced EntropicBrew as the sole root potion (PaidOptionalPotionCount == 0) with ReptileTrinket:
        //     drinking EntropicBrew alone gives +3 Strength (Strike deals 9 < 12 -> eats 20 HP), whereas also
        //     drinking a generated output gives +6 Strength -> Turn-1 lethal with 0 HP lost (saves 20 > 9 carry).
        RunCheck(outcomes, SuiteFName, "F1/ForcedEntropicBrew-DrinksGeneratedPotion", () =>
        {
            CombatState? combat = null;
            List<string> generated = [];
            for (int attempt = 0; attempt < 16; attempt++)
            {
                CombatState candidate = StartConfiguredCombat(
                    loop,
                    new CombatSetupSpec
                    {
                        CharacterId = "IRONCLAD",
                        EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                        Seed = $"STRATF1_{attempt}",
                        ClearStarterDeck = true,
                        ClearStarterRelics = true,
                        Relics = ["REPTILE_TRINKET"],
                        PlayerMaxHp = 80,
                        PlayerHp = 60,
                        PotionSlotCount = 3,
                        Potions = ["ENTROPIC_BREW", "BLOCK_POTION", "BLOCK_POTION"],
                        // AcidGoop base 4 + 16 Strength = 20 damage on Turn 1; Strike deals 6 (+3 per potion drunk).
                        InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 16, OnPlayer: false, EnemyIndex: 0)],
                        Cards =
                        [
                            new CardInjectionSpec("STRIKE_IRONCLAD"),
                            new CardInjectionSpec("DEFEND_IRONCLAD"),
                        ],
                    },
                    enemyHpBySlot: [12]);
                generated = InspectEntropicGeneratedEntries(candidate, entropicSlot: 0);
                if (generated.Count == 1)
                {
                    combat = candidate;
                    break;
                }
                RealCombatDriver.CleanupActiveRun();
            }

            Check(combat != null && generated.Count == 1,
                "F1: failed to find a deterministic seed where Forced EntropicBrew rolls a combat-usable paid generated potion.");

            PersistedPotionDirective[] directives =
            [
                new(0, "ENTROPIC_BREW", SolverPotionDirective.Force),
                new(1, "BLOCK_POTION", SolverPotionDirective.Disabled),
                new(2, "BLOCK_POTION", SolverPotionDirective.Disabled),
            ];
            SolverResult result = SolveWithPolicy(
                combat!,
                stopAtZeroLoss: true,
                potionDirectives: directives);
            AssertVictory(result, "F1/ForcedEntropicBrew-DrinksGeneratedPotion");
            Check(result.ExplicitPotionCount >= 2
                && result.Snapshot.CumulativePlayerHpLost == 0
                && result.CombatEndedTurn == 1,
                $"F1: Forced EntropicBrew must allow drinking generated output ({generated[0]}) for Turn-1 0-HP lethal; got explicitPotions={result.ExplicitPotionCount}, hpLost={result.Snapshot.CumulativePlayerHpLost}, turn={result.CombatEndedTurn}, actions=[{FormatActions(result)}].");
        });

        // F2: Custom PotionThresholds override on combat-generated potions:
        //     AcidGoop deals 4 + 2 Strength = 6 HP on Turn 1; Strike deals 6 (+3 per potion via ReptileTrinket).
        //     Drinking only Forced EntropicBrew leaves enemy at 3 HP -> takes 6 HP on Turn 1 and kills Turn 2.
        //     Also drinking the generated potion deals 12 -> Turn-1 lethal saving exact 6 HP.
        //     - Override = 25 (> 6): MUST keep generated potion (ExplicitPotionCount == 1, HpLost == 6).
        //     - Override = 2  (< 6): MUST drink generated potion (ExplicitPotionCount == 2, HpLost == 0, Turn == 1).
        RunCheck(outcomes, SuiteFName, "F2/GeneratedPotion-RespectsCustomThreshold", () =>
        {
            CombatState? combat = null;
            List<string> generated = [];
            for (int attempt = 0; attempt < 32; attempt++)
            {
                CombatState candidate = StartConfiguredCombat(
                    loop,
                    new CombatSetupSpec
                    {
                        CharacterId = "IRONCLAD",
                        EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                        Seed = $"STRATF2_{attempt}",
                        ClearStarterDeck = true,
                        ClearStarterRelics = true,
                        Relics = ["REPTILE_TRINKET"],
                        PlayerMaxHp = 80,
                        PlayerHp = 60,
                        PotionSlotCount = 3,
                        Potions = ["ENTROPIC_BREW", "BLOCK_POTION", "BLOCK_POTION"],
                        // AcidGoop base 4 + 2 Strength = 6 damage on Turn 1; Turn 2 is Inhale (0 dmg).
                        InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 2, OnPlayer: false, EnemyIndex: 0)],
                        Cards = [new CardInjectionSpec("STRIKE_IRONCLAD")],
                    },
                    enemyHpBySlot: [12]);
                generated = InspectEntropicGeneratedEntries(candidate, entropicSlot: 0, requirePureReptileTrinketBenefit: true);
                if (generated.Count == 1)
                {
                    combat = candidate;
                    break;
                }
                RealCombatDriver.CleanupActiveRun();
            }

            Check(combat != null && generated.Count == 1,
                "F2: failed to find a deterministic seed where Forced EntropicBrew rolls a pure non-heal generated potion.");

            PersistedPotionDirective[] directives =
            [
                new(0, "ENTROPIC_BREW", SolverPotionDirective.Force),
                new(1, "BLOCK_POTION", SolverPotionDirective.Disabled),
                new(2, "BLOCK_POTION", SolverPotionDirective.Disabled),
            ];
            Dictionary<string, int> highOverrides = new(StringComparer.Ordinal) { [generated[0]] = 25 };
            Dictionary<string, int> lowOverrides = new(StringComparer.Ordinal) { [generated[0]] = 2 };

            SolverResult highRes = SolveWithPolicy(
                combat!,
                stopAtZeroLoss: false,
                potionDirectives: directives,
                potionThresholdOverrides: highOverrides);
            AssertVictory(highRes, "F2/HighThreshold");
            Check(highRes.ExplicitPotionCount == 1
                && highRes.Snapshot.CumulativePlayerHpLost == 6,
                $"F2/HighThreshold: generated potion {generated[0]} with override=25 must be kept (6 HP saved < 25); got explicitPotions={highRes.ExplicitPotionCount}, hpLost={highRes.Snapshot.CumulativePlayerHpLost}, actions=[{FormatActions(highRes)}].");

            SolverResult lowRes = SolveWithPolicy(
                combat!,
                stopAtZeroLoss: false,
                potionDirectives: directives,
                potionThresholdOverrides: lowOverrides);
            AssertVictory(lowRes, "F2/LowThreshold");
            Check(lowRes.ExplicitPotionCount == 2
                && lowRes.Snapshot.CumulativePlayerHpLost == 0
                && lowRes.CombatEndedTurn == 1,
                $"F2/LowThreshold: generated potion {generated[0]} with override=2 must be drunk (6 HP saved > 2); got explicitPotions={lowRes.ExplicitPotionCount}, hpLost={lowRes.Snapshot.CumulativePlayerHpLost}, turn={lowRes.CombatEndedTurn}, actions=[{FormatActions(lowRes)}].");
        });
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static CombatState StartConfiguredCombat(
        MainLoopContext loop,
        CombatSetupSpec spec,
        int[]? enemyHpBySlot = null)
    {
        CombatState combat = RealCombatDriver.StartCombat(loop, spec);
        Check(RealCombatDriver.GetLiveOutcome(combat) == HotCombatOutcome.Ongoing,
            $"StartConfiguredCombat({spec.Seed}): combat unexpectedly ended during setup ({RealCombatDriver.GetLiveOutcome(combat)}).");

        if (enemyHpBySlot != null)
        {
            for (int i = 0; i < enemyHpBySlot.Length && i < combat.Enemies.Count; i++)
            {
                int targetHp = enemyHpBySlot[i];
                if (targetHp <= 0)
                    continue;
                Creature enemy = combat.Enemies[i];
                if (enemy.MaxHp < targetHp)
                    enemy.SetMaxHpInternal(targetHp);
                enemy.SetCurrentHpInternal(targetHp);
            }
        }

        return combat;
    }

    private static void ConfigureMadScienceImprovement(CombatState combat)
    {
        Player player = LocalContext.GetMe(combat)!;
        int configured = 0;
        foreach (MadScience ms in player.Deck.Cards.OfType<MadScience>())
        {
            ms.TinkerTimeType = CardType.Power;
            ms.TinkerTimeRider = TinkerTime.RiderEffect.Improvement;
            configured++;
        }
        foreach (MadScience ms in player.PlayerCombatState!.AllCards.OfType<MadScience>())
        {
            ms.TinkerTimeType = CardType.Power;
            ms.TinkerTimeRider = TinkerTime.RiderEffect.Improvement;
            configured++;
        }
        Check(configured > 0, "ConfigureMadScienceImprovement: no MadScience card found in deck or combat piles.");
    }

    private static int FindHandCardIndex(in CombatHotState state, HotRules rules, string cardEntry)
    {
        for (int i = 0; i < state.HandCount; i++)
        {
            ushort defId = state.Cards[i].CardDefId;
            if (defId < rules.Cards.Length && string.Equals(rules.Cards[defId].Entry, cardEntry, StringComparison.Ordinal))
                return i;
        }
        List<string> handEntries = new(state.HandCount);
        for (int i = 0; i < state.HandCount; i++)
        {
            ushort defId = state.Cards[i].CardDefId;
            handEntries.Add(defId < rules.Cards.Length ? rules.Cards[defId].Entry : "?");
        }
        throw new InvalidOperationException($"Hand does not contain expected card '{cardEntry}'; hand=[{string.Join(", ", handEntries)}].");
    }

    private static string FormatGrowthVector(in CombatHotState state)
    {
        ushort[] values = new ushort[GrowthCount];
        for (int i = 0; i < GrowthCount; i++)
            values[i] = state.Growth[i];
        return string.Join(",", values);
    }

    private static void PlayCardInHotKernel(
        ref CombatHotState state,
        ref HotColdSidecar? cold,
        HotRules rules,
        HotExecScratch scratch,
        string cardEntry,
        int targetEnemySlot)
    {
        int handIdx = FindHandCardIndex(in state, rules, cardEntry);
        HotStepResult res = HotCombatEngine.Step(
            ref state, ref cold, rules, scratch, HotAction.PlayCard(handIdx, targetEnemySlot));
        Check(res.Executed && !res.NeedsChoice,
            $"HotCombatEngine.Step({cardEntry}, slot={handIdx}, target={targetEnemySlot}) failed: Executed={res.Executed}, NeedsChoice={res.NeedsChoice}, Outcome={res.Outcome}.");
    }

    private static void AssertExactGrowth(
        in CombatHotState state,
        int expectedIndex,
        int expectedCount,
        int expectedLongTermValue,
        string label)
    {
        for (int i = 0; i < GrowthCount; i++)
        {
            int expected = i == expectedIndex ? expectedCount : 0;
            int actual = state.Growth[i];
            if (actual != expected)
            {
                throw new InvalidOperationException(
                    $"{label}: Growth[{i}] mismatch: expected {expected}, got {actual} (full Growth=[{FormatGrowthVector(in state)}], LTV={state.LongTermResourceValue}).");
            }
        }

        if (state.LongTermResourceValue != expectedLongTermValue)
        {
            throw new InvalidOperationException(
                $"{label}: LongTermResourceValue mismatch: expected {expectedLongTermValue}, got {state.LongTermResourceValue} (Growth=[{FormatGrowthVector(in state)}]).");
        }
    }

    // =========================================================================
    // Suite G: Retain Card Randomness End-to-End
    // =========================================================================

    private static void RunSuiteG_RetainCardRandomnessEndToEnd(
        MainLoopContext loop,
        List<CheckOutcome> outcomes)
    {
        static CombatState CreateRetainCombat(
            MainLoopContext loop,
            string characterId,
            string cardId,
            string seed)
            => StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = characterId,
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = seed,
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 10,
                    PlayerHp = 10,
                    PotionSlotCount = 1,
                    Potions = [],
                    // 30 incoming on turn 1: without the retained random-generation card the player
                    // dies at the first end turn, keeping the blocked-route search tiny and deterministic.
                    InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 30, OnPlayer: false, EnemyIndex: 0)],
                    Cards = [new CardInjectionSpec(cardId)],
                },
                enemyHpBySlot: [50]);

        static bool HasPlayCardOfDef(
            in CombatHotState state,
            ReadOnlySpan<HotAction> actions,
            ushort cardDefId)
        {
            for (int i = 0; i < actions.Length; i++)
            {
                if (actions[i].Kind != HotActionKind.PlayCard
                    || (uint)actions[i].SlotOrHandIdx >= (uint)state.HandCount)
                {
                    continue;
                }
                if (state.Cards[actions[i].SlotOrHandIdx].CardDefId == cardDefId)
                    return true;
            }
            return false;
        }

        RunCheck(outcomes, SuiteGName, "G0/Discovery-KernelCandidateFilter", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "DISCOVERY", "STRATG0");
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState rootState = root.RootState;
            ushort discoveryDef = root.Rules.GetCardDefId(HotCustomCardId.Discovery);
            Check(discoveryDef != 0, "G0: DISCOVERY must resolve to a HotKernel card definition.");

            Span<HotAction> unfiltered = stackalloc HotAction[128];
            int unfilteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, unfiltered);
            Check(HasPlayCardOfDef(in rootState, unfiltered[..unfilteredCount], discoveryDef),
                "G0: DISCOVERY must be a legal play candidate before the retain-randomness filter.");

            Span<HotAction> filtered = stackalloc HotAction[128];
            ReadOnlySpan<ushort> blocked = [discoveryDef];
            int filteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, filtered, blocked);
            Check(!HasPlayCardOfDef(in rootState, filtered[..filteredCount], discoveryDef),
                "G0: DISCOVERY must be removed when its card definition is blocked.");
            Check(filteredCount == 1 && filtered[0].Kind == HotActionKind.EndTurn,
                $"G0: the blocked filter should leave only EndTurn in this hand; got {filteredCount} actions.");
        });

        RunCheck(outcomes, SuiteGName, "G1/Discovery-SearchNeverPlays", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "DISCOVERY", "STRATG1");
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: true),
                ]);
            Check(!result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY"),
                $"G1: DISCOVERY MUST NEVER be planned when NeverPlay is set; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G2/Abundance-KernelCandidateFilter", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "REGENT", "ABUNDANCE", "STRATG2");
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState rootState = root.RootState;
            ushort abundanceDef = root.Rules.GetCardDefId(HotCustomCardId.Abundance);
            Check(abundanceDef != 0, "G2: ABUNDANCE must resolve to a HotKernel card definition.");

            Span<HotAction> unfiltered = stackalloc HotAction[128];
            int unfilteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, unfiltered);
            Check(HasPlayCardOfDef(in rootState, unfiltered[..unfilteredCount], abundanceDef),
                "G2: ABUNDANCE must be a legal play candidate before the retain-randomness filter.");

            Span<HotAction> filtered = stackalloc HotAction[128];
            ReadOnlySpan<ushort> blocked = [abundanceDef];
            int filteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, filtered, blocked);
            Check(!HasPlayCardOfDef(in rootState, filtered[..filteredCount], abundanceDef),
                "G2: ABUNDANCE must be removed when its card definition is blocked.");
        });

        RunCheck(outcomes, SuiteGName, "G3/Abundance-SearchNeverPlays", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "REGENT", "ABUNDANCE", "STRATG3");
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.AbundanceCardId,
                        PauseOnChoice: false,
                        NeverPlay: true),
                ]);
            Check(!result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "ABUNDANCE"),
                $"G3: ABUNDANCE MUST NEVER be planned when NeverPlay is set; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G4/DecisionsDecisions-AutoPlayChoiceFilter", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "REGENT",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG4",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 70,
                    ExtraStars = 6,
                    PotionSlotCount = 1,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("DECISIONS_DECISIONS"),
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("DEFEND_IRONCLAD"),
                    ],
                },
                enemyHpBySlot: [200]);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState state = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();
            ushort decisionsDef = root.Rules.GetCardDefId(HotCustomCardId.DecisionsDecisions);
            ushort discoveryDef = root.Rules.GetCardDefId(HotCustomCardId.Discovery);
            int decisionsHand = -1;
            for (int i = 0; i < state.HandCount; i++)
            {
                if (state.Cards[i].CardDefId == decisionsDef)
                {
                    decisionsHand = i;
                    break;
                }
            }
            Check(decisionsHand >= 0, "G4: DECISIONS_DECISIONS must be in the opening hand.");

            HotStepResult step = HotCombatEngine.Step(
                ref state,
                ref cold,
                root.Rules,
                scratch,
                HotAction.PlayCard(decisionsHand, -1),
                default);
            Check(step.Executed && step.NeedsChoice
                && scratch.PendingChoiceIntent == HotChoiceIntent.AutoPlay,
                $"G4: DECISIONS_DECISIONS must stop on an AutoPlay hand-card choice; " +
                $"executed={step.Executed} needs_choice={step.NeedsChoice} " +
                $"intent={scratch.PendingChoiceIntent} kind={scratch.PendingChoiceKind} " +
                $"hand={state.HandCount} energy={state.Energy} cards=" +
                $"{(state.HandCount > 0 ? string.Join(',', Enumerable.Range(0, state.HandCount).Select(i => root.Rules.Cards[state.Cards[i].CardDefId].Entry)) : "-")}.");

            Span<HotChoiceSelection> options = stackalloc HotChoiceSelection[32];
            int unfilteredCount = HotCombatEngine.EnumerateChoiceOptions(
                in state, cold, root.Rules, scratch, options);
            bool unfilteredHasDiscovery = false;
            for (int i = 0; i < unfilteredCount; i++)
            {
                if (options[i].CardDefId == discoveryDef)
                    unfilteredHasDiscovery = true;
            }
            Check(unfilteredHasDiscovery,
                "G4: DISCOVERY must be an AutoPlay candidate before the retain-randomness filter.");

            int filteredCount = HotCombatEngine.EnumerateChoiceOptions(
                in state, cold, root.Rules, scratch, options, [discoveryDef]);
            bool filteredHasDiscovery = false;
            for (int i = 0; i < filteredCount; i++)
            {
                if (options[i].CardDefId == discoveryDef)
                    filteredHasDiscovery = true;
            }
            Check(!filteredHasDiscovery,
                "G4: DISCOVERY must be removed from AutoPlay choice candidates when NeverPlay is set.");
        });

        RunCheck(outcomes, SuiteGName, "G5/RetainChoicePausePlanIndex", () =>
        {
            SolverSettingsData previous = SolverSettings.Current;
            try
            {
                SolverSettings.ApplyForTesting(previous with
                {
                    RetainCardRandomnessRules =
                    [
                        new RetainCardRandomnessRule(
                            RetainCardRandomnessPolicy.DiscoveryCardId,
                            PauseOnChoice: true,
                            NeverPlay: false),
                        new RetainCardRandomnessRule(
                            RetainCardRandomnessPolicy.AbundanceCardId,
                            PauseOnChoice: true,
                            NeverPlay: false),
                    ],
                });

                PlanAction directDiscovery = new(PlanActionKind.PlayCard, Turn: 1, CardId: "DISCOVERY");
                PlanCardChoice discoveryChoice = new(
                    PlanChoiceEffect.GenerateToHand,
                    PileType.None,
                    [],
                    SourceId: "DISCOVERY");
                Check(SolverController.ResolveRetainCardChoicePausePlanIndexForTesting(
                        directDiscovery,
                        [discoveryChoice]) == 0,
                    "G5: a directly played DISCOVERY must pause at its own card-choice plan.");

                PlanAction decisions = new(PlanActionKind.PlayCard, Turn: 1, CardId: "DECISIONS_DECISIONS");
                PlanCardChoice decisionsChoice = new(
                    PlanChoiceEffect.AutoPlayRepeated,
                    PileType.Hand,
                    [],
                    SourceId: "DECISIONS_DECISIONS");
                Check(SolverController.ResolveRetainCardChoicePausePlanIndexForTesting(
                        decisions,
                        [decisionsChoice, discoveryChoice]) == 1,
                    "G5: DECISIONS_DECISIONS must pause at the nested DISCOVERY choice, not at the skill picker.");

                SolverSettings.ApplyForTesting(previous with { RetainCardRandomnessRules = [] });
                Check(SolverController.ResolveRetainCardChoicePausePlanIndexForTesting(
                        directDiscovery,
                        [discoveryChoice]) == -1,
                    "G5: pause plan detection must be disabled when both retain options are off.");
            }
            finally
            {
                SolverSettings.ApplyForTesting(previous);
            }
        });

        RunCheck(outcomes, SuiteGName, "G6/Splash-SupportedFilterAndNeverPlay", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "SPLASH", "STRATG6");
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState rootState = root.RootState;
            ushort splashDef = root.Rules.GetCardDefId(HotCustomCardId.Splash);
            Check(splashDef != 0, "G6: SPLASH must resolve to a HotKernel card definition.");

            Span<HotAction> unfiltered = stackalloc HotAction[128];
            int unfilteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, unfiltered);
            Check(HasPlayCardOfDef(in rootState, unfiltered[..unfilteredCount], splashDef),
                "G6: SPLASH must be a legal play candidate before the retain-randomness filter.");

            Span<HotAction> filtered = stackalloc HotAction[128];
            ReadOnlySpan<ushort> blocked = [splashDef];
            int filteredCount = HotCombatEngine.EnumerateLegalActions(
                in rootState, root.RootCold, root.Rules, filtered, blocked);
            Check(!HasPlayCardOfDef(in rootState, filtered[..filteredCount], splashDef),
                "G6: SPLASH must be removed when its card definition is blocked.");

            SolverResult result = SolveWithPolicy(
                CreateRetainCombat(loop, "IRONCLAD", "SPLASH", "STRATG6B"),
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.SplashCardId,
                        PauseOnChoice: false,
                        NeverPlay: true),
                ]);
            Check(!result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "SPLASH"),
                $"G6: SPLASH MUST NEVER be planned when NeverPlay is set; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G7/RouteCacheIdentityTracksNeverPlay", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "DISCOVERY", "STRATG7");
            SolverSettingsData previous = SolverSettings.Current;
            try
            {
                SolverSettings.ApplyForTesting(previous with { RetainCardRandomnessRules = [] });
                SearchPolicySnapshot offPolicy = SolverController.CaptureSearchPolicy(
                    SolverSettings.Capture(), combat, includeTurnSetup: false, theftPolicy: null);
                SolverSettings.ApplyForTesting(previous with
                {
                    RetainCardRandomnessRules =
                    [
                        new RetainCardRandomnessRule(
                            RetainCardRandomnessPolicy.DiscoveryCardId,
                            PauseOnChoice: false,
                            NeverPlay: true),
                    ],
                });
                SearchPolicySnapshot onPolicy = SolverController.CaptureSearchPolicy(
                    SolverSettings.Capture(), combat, includeTurnSetup: false, theftPolicy: null);

                Guid solverMvid = typeof(SolvedRouteCache).Module.ModuleVersionId;
                Guid gameMvid = typeof(CombatState).Module.ModuleVersionId;
                byte[] offBytes = SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, offPolicy);
                byte[] onBytes = SolvedRouteCache.SerializeFixedIdentityForTest(solverMvid, gameMvid, onPolicy);
                Check(!offBytes.AsSpan().SequenceEqual(onBytes),
                    "G7: the solved-route cache identity must change when NeverPlay rules change, " +
                    "otherwise a cached route computed while the card was still playable is replayed.");
            }
            finally
            {
                SolverSettings.ApplyForTesting(previous);
            }
        });

        RunCheck(outcomes, SuiteGName, "G8/MinPlays-TargetBeforeLethal", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG8",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 70,
                    PotionSlotCount = 1,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                    ],
                },
                enemyHpBySlot: [4]);
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 1),
                ]);
            Check(result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY"),
                $"G8: the plan must play DISCOVERY before killing the enemy; actions=[{FormatActions(result)}].");
            Check(result.Snapshot.RetainCardPlayCounts.Length >= 3
                && result.Snapshot.RetainCardPlayCounts[0] >= 1,
                "G8: materialized snapshot must record at least one DISCOVERY play.");
        });

        RunCheck(outcomes, SuiteGName, "G9/MinPlays-SatisfiedWithoutSurvival", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "DISCOVERY", "STRATG9");
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 1),
                ]);
            Check(result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY"),
                $"G9: even without a survival route the plan must prioritize playing DISCOVERY; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G11/MinPlays-AtLeastTwice", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG11",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 70,
                    PotionSlotCount = 1,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("DISCOVERY"),
                    ],
                },
                enemyHpBySlot: [50]);
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 2),
                ]);
            int discoveryPlays = result.BestNode.Actions.Count(static action =>
                action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY");
            Check(discoveryPlays >= 2
                && result.Snapshot.RetainCardPlayCounts.Length >= 3
                && result.Snapshot.RetainCardPlayCounts[0] >= 2,
                $"G11: MinPlays=2 must plan at least two DISCOVERY plays; plays={discoveryPlays} actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G12/MinPlays-MultipleTargetsTogether", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG12",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 10,
                    PlayerHp = 10,
                    PotionSlotCount = 1,
                    Potions = [],
                    InitialPowers = [new PowerInjectionSpec("STRENGTH_POWER", 30, OnPlayer: false, EnemyIndex: 0)],
                    Cards =
                    [
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("SPLASH"),
                    ],
                },
                enemyHpBySlot: [50]);
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 1),
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.SplashCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 1),
                ]);
            Check(result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY")
                && result.BestNode.Actions.Any(static action =>
                    action.Kind == PlanActionKind.PlayCard && action.CardId == "SPLASH")
                && result.Snapshot.RetainCardPlayCounts.Length >= 3
                && result.Snapshot.RetainCardPlayCounts[0] >= 1
                && result.Snapshot.RetainCardPlayCounts[2] >= 1,
                $"G12: multiple MinPlays targets must all be satisfied even without survival; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G13/MinPlays-FallbackMostPlays", () =>
        {
            CombatState combat = CreateRetainCombat(loop, "IRONCLAD", "DISCOVERY", "STRATG13");
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 2),
                ]);
            int discoveryPlays = result.BestNode.Actions.Count(static action =>
                action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY");
            Check(discoveryPlays >= 1,
                $"G13: when the required count cannot be reached, fall back to the route with the most plays; actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G14/MinPlays-UnsatisfiableFallsBackToVictory", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG14",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 70,
                    PotionSlotCount = 1,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("ABUNDANCE"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                    ],
                },
                enemyHpBySlot: [4]);
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.AbundanceCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 5),
                ]);
            int abundancePlays = result.BestNode.Actions.Count(static action =>
                action.Kind == PlanActionKind.PlayCard && action.CardId == "ABUNDANCE");
            Check(abundancePlays == 1
                && result.Snapshot.AllEnemiesDead
                && !result.Snapshot.PlayerDead
                && result.ComparisonQuality?.Won == true
                && result.Snapshot.RetainCardPlayCounts.Length >= 3
                && result.Snapshot.RetainCardPlayCounts[1] == 1,
                $"G14: an unsatisfiable MinPlays target must still fall back to the max-play victory route; " +
                $"plays={abundancePlays} won={result.ComparisonQuality?.Won} all_dead={result.Snapshot.AllEnemiesDead} " +
                $"actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G15/MinPlays-HoldLethalUntilSatisfied", () =>
        {
            CombatState combat = StartConfiguredCombat(
                loop,
                new CombatSetupSpec
                {
                    CharacterId = "IRONCLAD",
                    EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                    Seed = "STRATG15",
                    ClearStarterDeck = true,
                    ClearStarterRelics = true,
                    PlayerMaxHp = 70,
                    PlayerHp = 70,
                    PotionSlotCount = 1,
                    Potions = [],
                    Cards =
                    [
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("DISCOVERY"),
                        new CardInjectionSpec("STRIKE_IRONCLAD"),
                    ],
                },
                enemyHpBySlot: [4]);
            SolverResult result = SolveWithPolicy(
                combat,
                stopAtZeroLoss: false,
                maxDegreeOfParallelism: 4,
                retainCardRandomnessRules:
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: false,
                        NeverPlay: false,
                        RequireMinPlays: true,
                        MinPlays: 2),
                ]);
            int discoveryPlays = result.BestNode.Actions.Count(static action =>
                action.Kind == PlanActionKind.PlayCard && action.CardId == "DISCOVERY");
            Check(discoveryPlays == 2
                && result.Snapshot.AllEnemiesDead
                && !result.Snapshot.PlayerDead
                && result.ComparisonQuality?.Won == true
                && result.BestNode.Actions[^1].Kind == PlanActionKind.PlayCard
                && result.BestNode.Actions[^1].CardId == "STRIKE_IRONCLAD",
                $"G15: lethal must be held until both DISCOVERY plays satisfy MinPlays=2; " +
                $"plays={discoveryPlays} won={result.ComparisonQuality?.Won} actions=[{FormatActions(result)}].");
        });

        RunCheck(outcomes, SuiteGName, "G10/PauseNeverCoexistAndChoiceMatch", () =>
        {
            SolverSettingsData previous = SolverSettings.Current;
            try
            {
                SolverSettings.ApplyForTesting(previous with
                {
                    RetainCardRandomnessRules =
                    [
                        new RetainCardRandomnessRule(
                            RetainCardRandomnessPolicy.DiscoveryCardId,
                            PauseOnChoice: true,
                            NeverPlay: true),
                    ],
                });
                RetainCardRandomnessRule[] normalized = RetainCardRandomnessPolicy.Normalize(
                    SolverSettings.Current.RetainCardRandomnessRules);
                Check(RetainCardRandomnessPolicy.PauseOnChoice(normalized, "DISCOVERY")
                    && RetainCardRandomnessPolicy.NeverPlay(normalized, "DISCOVERY"),
                    "G10: PauseOnChoice and NeverPlay must coexist after normalization.");
                PlanAction directDiscovery = new(PlanActionKind.PlayCard, Turn: 1, CardId: "DISCOVERY");
                PlanCardChoice discoveryChoice = new(
                    PlanChoiceEffect.GenerateToHand,
                    PileType.None,
                    [],
                    SourceId: "DISCOVERY");
                Check(SolverController.ResolveRetainCardChoicePausePlanIndexForTesting(
                        directDiscovery,
                        [discoveryChoice]) == 0,
                    "G10: pause detection must stay active when NeverPlay is also enabled.");

                PlanCardChoice planned = new(
                    PlanChoiceEffect.GenerateToHand,
                    PileType.None,
                    [new PlanCardToken("STRIKE_IRONCLAD", 0, "key", 0, 0, "Strike")],
                    SourceId: "DISCOVERY");
                NativeChoiceObservedOption[] matching = [new("STRIKE_IRONCLAD", 0, "key")];
                NativeChoiceObservedOption[] different = [new("DEFEND_IRONCLAD", 0, "key2")];
                Check(SolverController.RetainCardPauseSelectionMatchesPlanForTesting(planned, matching)
                    && !SolverController.RetainCardPauseSelectionMatchesPlanForTesting(planned, different),
                    "G10: choice matching must accept the planned option and reject a different option.");
            }
            finally
            {
                SolverSettings.ApplyForTesting(previous);
            }
        });
    }

    private static SolverResult SolveWithPolicy(
        CombatState combat,
        GrowthValues growthBudgets = default,
        bool relicStrategyEnabled = true,
        RelicCounterRule[]? relicCounterRules = null,
        int? brightestFlameLimit = null,
        bool ignoreLongTermRewards = false,
        bool stopAtZeroLoss = true,
        SolverTheftPolicy? theftPolicyOverride = null,
        int maxDegreeOfParallelism = 1,
        PersistedPotionDirective[]? potionDirectives = null,
        Dictionary<string, int>? potionThresholdOverrides = null,
        RetainCardRandomnessRule[]? retainCardRandomnessRules = null)
    {
        SolverSearchProfile profile = SolverSearchProfile.Default;
        SolverSettings.ApplyForTesting(new SolverSettingsData
        {
            PerformanceMigrationVersion = SolverSettings.CurrentPerformanceMigrationVersion,
            PerformancePreset = SolverPerformancePreset.Medium,
            SearchMaxExpandedNodes = profile.MaxExpandedNodes,
            SearchBeamWidth = profile.BeamWidth,
            SearchTimeLimitSeconds = 15,
            SearchMaxDegreeOfParallelism = maxDegreeOfParallelism,
            SearchMaxCardBranchesPerNode = profile.MaxCardBranchesPerNode,
            SearchMaxPileChoiceBranchesPerAction = profile.MaxPileChoiceBranchesPerAction,
            SearchMaxHandChoiceBranchesPerAction = profile.MaxHandChoiceBranchesPerAction,
            StopAtAcceptableBattleHpLoss = stopAtZeroLoss,
            AcceptableBattleHpLoss = 0,
            OnlineStatisticsEnabled = false,
            SearchCompletionNotificationsEnabled = false,
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionDirectives = potionDirectives ?? [],
            PotionHpThresholdOverrides = potionThresholdOverrides,
            GrowthBudgets = growthBudgets,
            RelicStrategyEnabled = relicStrategyEnabled,
            RelicCounterRules = relicCounterRules ?? [],
            BrightestFlameMaxHpLossLimit = brightestFlameLimit,
            RetainCardRandomnessRules = retainCardRandomnessRules ?? [],
            IgnoreLongTermRewards = ignoreLongTermRewards,
        });

        BattleDamageTracker.Reset();
        BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
        CombatRootSnapshot root = CombatRootSnapshot.Capture(combat);
        SolverDisplayNames names = SolverDisplayNames.Capture(combat);
        SolverSettingsSnapshot settings = SolverSettings.Capture();
        SolverTheftPolicy? theftPolicy = theftPolicyOverride ?? SolverController.ResolveTheftPolicy(combat);
        SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(
            settings, combat, includeTurnSetup: false, theftPolicy: theftPolicy);

        return HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None, null);
    }

    private static void AssertVictory(SolverResult result, string label)
    {
        Check(result.Snapshot.AllEnemiesDead && !result.Snapshot.PlayerDead,
            $"{label}: expected Victory, got AllEnemiesDead={result.Snapshot.AllEnemiesDead}, PlayerDead={result.Snapshot.PlayerDead}, EnemyHp={result.Snapshot.EnemyHp}, Boundary={result.BoundaryReason}, actions=[{FormatActions(result)}].");
    }

    private static string FormatActions(SolverResult result)
        => string.Join(" -> ", result.BestNode.Actions.Select(static a =>
            $"T{a.Turn}:{a.Kind}:{(string.IsNullOrEmpty(a.CardId) ? a.PotionId : a.CardId)}"));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

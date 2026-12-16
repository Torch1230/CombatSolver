using System.Diagnostics;
using CombatSolver;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace OfflineSearchHarness;

/// <summary>
/// Targeted regression suite (<c>--verify-hot-import</c>) covering:
/// 1. Canonical import of <c>Wither+3 (Damage=12m)</c> (<c>Var0Delta==9</c>, 12 turn-end dmg);
/// 2. Variant scale protection for <c>Wither (Damage=12.0m)</c> (must create variant def, still deals 12 dmg);
/// 3. Next Aeonglass fake-upgrade advancing imported <c>Wither+3</c> to 15 dmg without double-counting;
/// 4. Stream T11 (4 imported + 1 newly generated Wither+3 + 40 enemy dmg vs 45 block -> 55 HP lost, 0 block)
///    and T12 (3 imported Wither+3 vs 35 block -> shield broken, 1 HP lost, 0 block; plus Blur residual-block check);
/// 5. Calculated attack regression (<c>CrescentSpear</c> with modified integer <c>CalculationBase</c> via <c>Var0Delta</c> counted once).
/// </summary>
internal static class HotImportRegressionChecks
{
    private sealed record CheckOutcome(string Name, bool Passed, long ElapsedMs, string? Error);

    private static string ResolveRepoRoot()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));

    public static int Run(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"--verify-hot-import 不接受额外参数：{string.Join(" ", args)}");
            return 2;
        }

        Stopwatch totalSw = Stopwatch.StartNew();
        Console.WriteLine("=== --verify-hot-import ===");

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
            OutputDirectory = Path.Combine(repoRoot, ".local", "offline-harness", "hot-import-regressions"),
        };

        List<CheckOutcome> outcomes = [];
        try
        {
            GameBootstrap.EnsureBootstrapped(loop, modOptions);

            RunCheck(outcomes, "1/WitherCanonicalImportAndTurnEndDamage", () => VerifyWitherCanonicalImport(loop));
            RunCheck(outcomes, "2/WitherVariantScaleImportAndTurnEndDamage", () => VerifyWitherVariantScaleProtection(loop));
            RunCheck(outcomes, "3/WitherNextFakeUpgradeAdvancesTo15WithoutDoubleCount", () => VerifyWitherNextFakeUpgradeAdvancesTo15(loop));
            RunCheck(outcomes, "4/WitherT11AndT12FixedActionHpAndBlock", () => VerifyWitherT11AndT12Scenarios(loop));
            RunCheck(outcomes, "5/CrescentSpearCalculatedAttackVar0NoDoubleCount", () => VerifyCrescentSpearVar0NoDoubleCount(loop));
            RunCheck(outcomes, "6/BoundedCardTitles", VerifyCardTitles);

            int passed = outcomes.Count(static o => o.Passed);
            int failed = outcomes.Count - passed;
            Console.WriteLine();
            Console.WriteLine(failed == 0
                ? $"ALL --verify-hot-import CHECKS PASSED: {passed}/{outcomes.Count} in {totalSw.ElapsedMilliseconds} ms"
                : $"--verify-hot-import FAILED: {passed}/{outcomes.Count} passed, {failed} failed in {totalSw.ElapsedMilliseconds} ms");
            return failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --verify-hot-import: {ex.GetType().Name}: {ex.Message}");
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

    private static void RunCheck(List<CheckOutcome> outcomes, string name, Action body)
    {
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            body();
            sw.Stop();
            outcomes.Add(new CheckOutcome(name, Passed: true, sw.ElapsedMilliseconds, Error: null));
            Console.WriteLine($"  [PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            outcomes.Add(new CheckOutcome(name, Passed: false, sw.ElapsedMilliseconds, Error: $"{ex.GetType().Name}: {ex.Message}"));
            Console.Error.WriteLine($"  [FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }

    private sealed class ForeignCard() : CardModel(0, CardType.Attack, CardRarity.Token, TargetType.AnyEnemy)
    {
        public override int MaxUpgradeLevel => int.MaxValue;
        public override string Title => throw new InvalidOperationException("Foreign title evaluated during warmup.");
        protected override void OnUpgrade() => throw new InvalidOperationException("Foreign upgrade executed during warmup.");
    }

    private static void VerifyCardTitles()
    {
        Dictionary<string, SolverDisplayNames.CardTitle> names = [];
        SolverDisplayNames.CaptureCanonicalTitle(names, new ForeignCard());
        Check(names.Count == 0, "Foreign card entered the vanilla title cache.");
        var repeated = new SolverDisplayNames.CardTitle("Test", int.MaxValue);
        Check(repeated.Format(int.MaxValue) == "Test+2147483647", "Incorrect multi-upgrade suffix.");

        CardModel shiv = ModelDb.Card<Shiv>().ToMutable();
        shiv.UpgradeInternal();
        shiv.FinalizeUpgradeInternal();
        Check(SolverUiModelNames.Card(shiv.Id.Entry, 1, "") == shiv.Title, "Single upgrade title mismatch.");
        CardModel dagger = ModelDb.Card<DingyDagger>().ToMutable();
        for (int level = 0; level <= 7; level++)
        {
            if (level > 0)
            {
                dagger.UpgradeInternal();
                dagger.FinalizeUpgradeInternal();
            }
            Check(SolverUiModelNames.Card(dagger.Id.Entry, level, "") == dagger.Title, $"Dagger title mismatch at {level}.");
        }
        Check(SolverUiModelNames.Card("FOREIGN", int.MaxValue, "Original") == "Original", "Lost original title.");
    }

    // =========================================================================
    // 1. Canonical import of Wither+3 (Damage=12m) -> Var0Delta==9, 12 turn-end dmg
    // =========================================================================
    private static void VerifyWitherCanonicalImport(MainLoopContext loop)
    {
        CombatState combat = StartAeonglassCombat(loop, seed: "WITHER01", playerMaxHp: 100, playerHp: 100, extraCards: []);
        Player player = LocalContext.GetMe(combat)!;
        Aeonglass aeonglass = GetAeonglass(combat);
        aeonglass.WitherUpgradeCount = 3;
        ForceMonsterMove(aeonglass, "INCREASING_INTENSITY_MOVE");

        Wither liveWither = AddWitherToHand(loop, combat, player);
        Check(SolverDisplayNames.Capture(combat).Card(liveWither) == liveWither.Title, "Lost live Wither title.");
        Check(liveWither._fakeUpgradeLevel == 3 && liveWither.DynamicVars.Damage.BaseValue == 12m,
            $"Live setup expected Wither+3 Damage=12m, got +{liveWither._fakeUpgradeLevel} Damage={liveWither.DynamicVars.Damage.BaseValue}.");

        string liveStamp = HotContinuationStamp.StripModStampSections(ContinuationStamp.CaptureLive(combat).StateText);
        HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
        CombatHotState s = root.RootState;
        HotColdSidecar? cold = root.RootCold;
        string hotStamp = HotContinuationStamp.CaptureFromHot(in s, cold, root.Rules);
        Check(string.Equals(liveStamp, hotStamp, StringComparison.Ordinal),
            $"Root stamp diverged on canonical Wither+3 import: {string.Join(" | ", new ContinuationStamp(liveStamp).DescribeDifferences(new ContinuationStamp(hotStamp), 5))}");

        int handIdx = FindSingleWitherInHand(in s, root.Rules);
        HotCard card = s.Cards[handIdx];
        HotCardDef def = root.Rules.Cards[card.CardDefId];

        Check(def.DefId == def.CanonicalDefId,
            $"Expected canonical Wither reuse (DefId==CanonicalDefId), got DefId={def.DefId}, CanonicalDefId={def.CanonicalDefId}.");
        Check(def.BaseDamage == 3, $"Expected canonical Wither BaseDamage=3, got {def.BaseDamage}.");
        Check(card.Var0Delta == 9, $"Expected Wither+3 Var0Delta=9, got {card.Var0Delta}.");
        Check(card.CardPrivate == 3, $"Expected Wither+3 CardPrivate=3, got {card.CardPrivate}.");
        Check(HotRules.GetCardVarValue(in card, def, def.Var0Index, cold) == 12m,
            $"Expected GetCardVarValue=12m, got {HotRules.GetCardVarValue(in card, def, def.Var0Index, cold)}.");

        HotExecScratch scratch = new();
        HotStepResult step = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
        Check(step.Executed && !step.NeedsChoice, "EndTurn failed on canonical Wither+3.");
        Check(s.Player.CurrentHp == 88 && s.Player.Block == 0,
            $"Expected HP=88 (12 turn-end dmg), Block=0; got HP={s.Player.CurrentHp}, Block={s.Player.Block}.");

        // Cross-check against live STS2 execution
        HotCombatOutcome liveOutcome = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn());
        Check(liveOutcome == HotCombatOutcome.Ongoing, $"Unexpected live outcome: {liveOutcome}.");
        Check(player.Creature.CurrentHp == 88 && player.Creature.Block == 0,
            $"Live STS2 mismatch: expected HP=88 Block=0, got HP={player.Creature.CurrentHp} Block={player.Creature.Block}.");
    }

    // =========================================================================
    // 2. Variant path protection: Wither Damage=12.0m (different decimal scale)
    // =========================================================================
    private static void VerifyWitherVariantScaleProtection(MainLoopContext loop)
    {
        CombatState combat = StartAeonglassCombat(loop, seed: "WITHER02", playerMaxHp: 100, playerHp: 100, extraCards: []);
        Player player = LocalContext.GetMe(combat)!;
        Aeonglass aeonglass = GetAeonglass(combat);
        aeonglass.WitherUpgradeCount = 3;
        ForceMonsterMove(aeonglass, "INCREASING_INTENSITY_MOVE");

        Wither liveWither = AddWitherToHand(loop, combat, player);
        liveWither.DynamicVars.Damage.BaseValue = 12.0m; // scale=1, bits differ from 12m (scale=0)

        HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
        CombatHotState s = root.RootState;
        HotColdSidecar? cold = root.RootCold;

        int handIdx = FindSingleWitherInHand(in s, root.Rules);
        HotCard card = s.Cards[handIdx];
        HotCardDef def = root.Rules.Cards[card.CardDefId];

        Check(def.DefId != def.CanonicalDefId,
            $"Expected variant def for Damage=12.0m (DefId!=CanonicalDefId), but reused canonical DefId={def.DefId}.");
        Check(def.BaseDamage == 12, $"Expected variant Wither BaseDamage=12, got {def.BaseDamage}.");
        Check(card.Var0Delta == 0, $"Expected variant Wither Var0Delta=0, got {card.Var0Delta}.");
        Check(card.CardPrivate == 3, $"Expected variant Wither CardPrivate=3, got {card.CardPrivate}.");

        HotExecScratch scratch = new();
        HotStepResult step = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
        Check(step.Executed && !step.NeedsChoice, "EndTurn failed on variant Wither (12.0m).");
        Check(s.Player.CurrentHp == 88 && s.Player.Block == 0,
            $"Expected HP=88 (12 turn-end dmg from variant def), Block=0; got HP={s.Player.CurrentHp}, Block={s.Player.Block}.");

        // Also verify that Aeonglass's INCREASING_INTENSITY_MOVE advanced this variant card cleanly to 15 dmg (12 + 3)
        int upgradedVariantIdx = FindCardByDefId(in s, def.DefId);
        Check(upgradedVariantIdx >= 0, "Could not locate variant Wither after EndTurn.");
        HotCard upgradedVariant = s.Cards[upgradedVariantIdx];
        Check(upgradedVariant.CardPrivate == 4 && upgradedVariant.Var0Delta == 3 && def.GetDamage(upgradedVariant.UpgradeLevel, upgradedVariant.Var0Delta) == 15,
            $"Variant Wither after fake upgrade expected CardPrivate=4 Var0Delta=3 GetDamage=15, got CardPrivate={upgradedVariant.CardPrivate} Var0Delta={upgradedVariant.Var0Delta} GetDamage={def.GetDamage(upgradedVariant.UpgradeLevel, upgradedVariant.Var0Delta)}.");
    }

    // =========================================================================
    // 3. Next Aeonglass fake upgrade advances imported Wither+3 (12) -> 15 with no double-count
    // =========================================================================
    private static void VerifyWitherNextFakeUpgradeAdvancesTo15(MainLoopContext loop)
    {
        CombatState combat = StartAeonglassCombat(loop, seed: "WITHER03", playerMaxHp: 100, playerHp: 100, extraCards: []);
        Player player = LocalContext.GetMe(combat)!;
        Aeonglass aeonglass = GetAeonglass(combat);
        aeonglass.WitherUpgradeCount = 3;
        ForceMonsterMove(aeonglass, "INCREASING_INTENSITY_MOVE");

        Wither liveWither = AddWitherToHand(loop, combat, player);
        Check(liveWither._fakeUpgradeLevel == 3 && liveWither.DynamicVars.Damage.BaseValue == 12m,
            $"Setup expected Wither+3 Damage=12m, got +{liveWither._fakeUpgradeLevel} Damage={liveWither.DynamicVars.Damage.BaseValue}.");

        HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
        CombatHotState s = root.RootState;
        HotColdSidecar? cold = root.RootCold;
        HotExecScratch scratch = new();

        // Turn 1 EndTurn: Wither+3 deals 12 dmg (100 -> 88), then Aeonglass runs INCREASING_INTENSITY_MOVE:
        // fake-upgrades existing Wither (+3 -> +4, dmg 12 -> 15), increments WitherUpgradeCount (3 -> 4),
        // adds 1 new Wither (+4, dmg 15), and gains +3 Strength (Asc 0).
        HotStepResult t1 = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
        Check(t1.Executed && !t1.NeedsChoice, "Turn 1 EndTurn failed.");
        Check(s.Player.CurrentHp == 88, $"Turn 1 expected HP=88, got {s.Player.CurrentHp}.");
        Check(s.Enemies[0].AiRegs[1] == 4, $"Expected Aeonglass WitherUpgradeCount=4 after INCREASING_INTENSITY_MOVE, got {s.Enemies[0].AiRegs[1]}.");

        // Turn 2 starts: all Withers in combat (the imported one + newly added one) are drawn into hand and must be +4 / 15 dmg (NOT 24!).
        int witherCount = 0;
        for (int i = 0; i < s.HandCount; i++)
        {
            HotCard c = s.Cards[i];
            HotCardDef d = root.Rules.Cards[c.CardDefId];
            if (d.CardId != HotCustomCardId.Wither)
                continue;
            witherCount++;
            int dmg = d.GetDamage(c.UpgradeLevel, c.Var0Delta);
            Check(c.CardPrivate == 4 && c.Var0Delta == 12 && dmg == 15,
                $"Turn 2 Wither[{i}] expected CardPrivate=4 Var0Delta=12 GetDamage=15, got CardPrivate={c.CardPrivate} Var0Delta={c.Var0Delta} GetDamage={dmg}.");
        }
        Check(witherCount == 2, $"Expected 2 Wither+4 cards in Turn 2 hand (1 imported + 1 spawned), got {witherCount}.");

        // Turn 2 EndTurn: 2 x 15 = 30 Wither dmg + Aeonglass EBB_MOVE (22 base + 3 Strength = 25 dmg) = 55 total dmg (88 -> 33 HP)
        HotStepResult t2 = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
        Check(t2.Executed && !t2.NeedsChoice, "Turn 2 EndTurn failed.");
        Check(s.Player.CurrentHp == 33 && s.Player.Block == 0,
            $"Turn 2 expected HP=33 (88 - 2*15 - 25), Block=0; got HP={s.Player.CurrentHp}, Block={s.Player.Block}.");

        // Cross-check both turns against live STS2 execution
        HotCombatOutcome liveT1 = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn());
        Check(liveT1 == HotCombatOutcome.Ongoing && player.Creature.CurrentHp == 88,
            $"Live Turn 1 mismatch: outcome={liveT1}, HP={player.Creature.CurrentHp}.");
        HotCombatOutcome liveT2 = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn());
        Check(liveT2 == HotCombatOutcome.Ongoing && player.Creature.CurrentHp == 33 && player.Creature.Block == 0,
            $"Live Turn 2 mismatch: outcome={liveT2}, HP={player.Creature.CurrentHp}, Block={player.Creature.Block}.");
    }

    // =========================================================================
    // 4. Fixed-action scenarios matching stream T11 and T12 (HP AND remaining Block)
    // =========================================================================
    private static void VerifyWitherT11AndT12Scenarios(MainLoopContext loop)
    {
        // --- 4A: Stream T11 ---
        // 4 existing Wither+3 + 1 newly generated Wither+3 (spawned mid-turn by WitheringPresencePower)
        // + 40 enemy damage vs 45 Block => exact 55 HP lost, 0 remaining Block.
        {
            CombatState combat = StartAeonglassCombat(
                loop,
                seed: "WTHRT11A",
                playerMaxHp: 108,
                playerHp: 95,
                extraCards: [new CardInjectionSpec("DEFEND_SILENT")],
                initialPowers: [new PowerInjectionSpec("STRENGTH_POWER", 18, OnPlayer: false, EnemyIndex: 0)]);
            Player player = LocalContext.GetMe(combat)!;
            Aeonglass aeonglass = GetAeonglass(combat);
            aeonglass.WitherUpgradeCount = 3;
            ForceMonsterMove(aeonglass, "EBB_MOVE"); // Asc 0 base 22 + 18 Strength = 40 damage

            WitheringPresencePower? presence = aeonglass.Creature.Powers.OfType<WitheringPresencePower>().FirstOrDefault();
            Check(presence != null, "T11 setup missing WitheringPresencePower on Aeonglass.");
            presence!.DynamicVars["CardsLeft"].BaseValue = 1m;

            for (int i = 0; i < 4; i++)
                _ = AddWitherToHand(loop, combat, player);
            player.Creature.GainBlockInternal(40m); // + 5 from DefendSilent = 45 Block

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();

            int defendHandIdx = FindHandCardByEntry(in s, root.Rules, "DEFEND_SILENT");
            int hpBefore = s.Player.CurrentHp;
            Check(hpBefore == 95 && s.Player.Block == 40,
                $"T11 initial state expected HP=95 Block=40, got HP={hpBefore} Block={s.Player.Block}.");

            HotStepResult playDefend = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.PlayCard(defendHandIdx, -1));
            Check(playDefend.Executed && !playDefend.NeedsChoice, "T11 PlayCard(DEFEND_SILENT) failed.");
            Check(s.Player.Block == 45, $"T11 expected Block=45 after Defend, got {s.Player.Block}.");
            Check(CountWithersInHand(in s, root.Rules) == 5,
                $"T11 expected 5 Withers in hand (4 imported + 1 generated), got {CountWithersInHand(in s, root.Rules)}.");

            HotStepResult endTurn = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
            Check(endTurn.Executed && !endTurn.NeedsChoice, "T11 EndTurn failed.");
            int hpLost = hpBefore - s.Player.CurrentHp;
            Check(hpLost == 55 && s.Player.Block == 0,
                $"T11 expected HP lost=55 (5*12 + 40 - 45) and remaining Block=0, got HP lost={hpLost} (HP={s.Player.CurrentHp}), Block={s.Player.Block}.");

            // Cross-check live STS2
            CardModel liveDefend = player.PlayerCombatState!.Hand.Cards.First(static c => c.Id.Entry == "DEFEND_SILENT");
            Check(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(liveDefend)) == HotCombatOutcome.Ongoing,
                "T11 live PlayCard(DEFEND_SILENT) failed.");
            Check(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn()) == HotCombatOutcome.Ongoing,
                "T11 live EndTurn failed.");
            int liveHpLost = 95 - player.Creature.CurrentHp;
            Check(liveHpLost == 55 && player.Creature.Block == 0,
                $"T11 live STS2 mismatch: expected HP lost=55 Block=0, got HP lost={liveHpLost} Block={player.Creature.Block}.");
        }

        RealCombatDriver.CleanupActiveRun();

        // --- 4B: Stream T12 ---
        // 3 existing Wither+3 vs 35 Block (0 enemy attack damage) => exact shield break (Block=0) + 1 HP lost.
        {
            CombatState combat = StartAeonglassCombat(loop, seed: "WTHRT12A", playerMaxHp: 108, playerHp: 40, extraCards: []);
            Player player = LocalContext.GetMe(combat)!;
            Aeonglass aeonglass = GetAeonglass(combat);
            aeonglass.WitherUpgradeCount = 3;
            ForceMonsterMove(aeonglass, "INCREASING_INTENSITY_MOVE");

            for (int i = 0; i < 3; i++)
                _ = AddWitherToHand(loop, combat, player);
            player.Creature.GainBlockInternal(35m);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();

            HotStepResult endTurn = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
            Check(endTurn.Executed && !endTurn.NeedsChoice, "T12 EndTurn failed.");
            int hpLost = 40 - s.Player.CurrentHp;
            Check(hpLost == 1 && s.Player.Block == 0,
                $"T12 expected shield break (Block=0) and HP lost=1 (3*12 - 35), got HP lost={hpLost}, Block={s.Player.Block}.");

            Check(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn()) == HotCombatOutcome.Ongoing,
                "T12 live EndTurn failed.");
            Check(40 - player.Creature.CurrentHp == 1 && player.Creature.Block == 0,
                $"T12 live STS2 mismatch: expected HP lost=1 Block=0, got HP lost={40 - player.Creature.CurrentHp} Block={player.Creature.Block}.");
        }

        RealCombatDriver.CleanupActiveRun();

        // --- 4C: Remaining-Block preservation check (3 existing Wither+3 vs 40 Block + Blur) ---
        // Verifies exact remaining Block = 40 - 36 = 4 (rather than 40 - 9 = 31) and 0 HP lost.
        {
            CombatState combat = StartAeonglassCombat(
                loop,
                seed: "WTHRT12B",
                playerMaxHp: 108,
                playerHp: 40,
                extraCards: [],
                initialPowers: [new PowerInjectionSpec("BLUR_POWER", 1, OnPlayer: true)]);
            Player player = LocalContext.GetMe(combat)!;
            Aeonglass aeonglass = GetAeonglass(combat);
            aeonglass.WitherUpgradeCount = 3;
            ForceMonsterMove(aeonglass, "INCREASING_INTENSITY_MOVE");

            for (int i = 0; i < 3; i++)
                _ = AddWitherToHand(loop, combat, player);
            player.Creature.GainBlockInternal(40m);

            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState s = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();

            HotStepResult endTurn = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.EndTurn());
            Check(endTurn.Executed && !endTurn.NeedsChoice, "T12-Blur EndTurn failed.");
            Check(s.Player.CurrentHp == 40 && s.Player.Block == 4,
                $"T12-Blur expected HP=40 (0 lost) and remaining Block=4 (40 - 3*12), got HP={s.Player.CurrentHp}, Block={s.Player.Block}.");

            Check(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn()) == HotCombatOutcome.Ongoing,
                "T12-Blur live EndTurn failed.");
            Check(player.Creature.CurrentHp == 40 && player.Creature.Block == 4,
                $"T12-Blur live STS2 mismatch: expected HP=40 Block=4, got HP={player.Creature.CurrentHp} Block={player.Creature.Block}.");
        }
    }

    // =========================================================================
    // 5. Calculated attack regression (CrescentSpear): Var0Delta counted ONCE
    // =========================================================================
    private static void VerifyCrescentSpearVar0NoDoubleCount(MainLoopContext loop)
    {
        CombatState combat = RealCombatDriver.StartCombat(
            loop,
            new CombatSetupSpec
            {
                CharacterId = "REGENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "CSPEAR01",
                ClearStarterDeck = true,
                ClearStarterRelics = true,
                PlayerMaxHp = 80,
                PlayerHp = 80,
                ExtraEnergy = 2,
                ExtraStars = 3,
                Cards = [new CardInjectionSpec("CRESCENT_SPEAR")],
            });

        Player player = LocalContext.GetMe(combat)!;
        Creature enemy = combat.Enemies[0];
        enemy.SetMaxHpInternal(100);
        enemy.SetCurrentHpInternal(100);

        CrescentSpear liveSpear = player.PlayerCombatState!.Hand.Cards.OfType<CrescentSpear>().Single();
        liveSpear.DynamicVars.CalculationBase.UpgradeValueBy(3m); // 8m -> 11m (integer Var0 delta = +3)
        Check(liveSpear.DynamicVars.CalculationBase.BaseValue == 11m,
            $"Setup expected CrescentSpear CalculationBase=11m, got {liveSpear.DynamicVars.CalculationBase.BaseValue}.");

        HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
        CombatHotState s = root.RootState;
        HotColdSidecar? cold = root.RootCold;

        int handIdx = FindHandCardByEntry(in s, root.Rules, "CRESCENT_SPEAR");
        HotCard card = s.Cards[handIdx];
        HotCardDef def = root.Rules.Cards[card.CardDefId];

        Check(def.DefId == def.CanonicalDefId,
            $"Expected CrescentSpear canonical reuse after Var0 import fix, got DefId={def.DefId}, CanonicalDefId={def.CanonicalDefId}.");
        Check(def.Var0Index == 0 && string.Equals(def.OrderedVarNames[0], "CalculationBase", StringComparison.Ordinal),
            $"Expected Var0Index=0 ('CalculationBase'), got Var0Index={def.Var0Index} ({(def.Var0Index < def.OrderedVarNames.Length ? def.OrderedVarNames[def.Var0Index] : "OOB")}).");
        Check(card.Var0Delta == 3, $"Expected CrescentSpear Var0Delta=3, got {card.Var0Delta}.");

        // 1 star-cost card in combat (CrescentSpear itself) -> dmg = 11 + 2 * 1 = 13 (NOT 16!)
        HotExecScratch scratch = new();
        HotStepResult step = HotCombatEngine.Step(ref s, ref cold, root.Rules, scratch, HotAction.PlayCard(handIdx, 0));
        Check(step.Executed && !step.NeedsChoice, "CrescentSpear PlayCard failed in HotKernel.");
        int hotDmg = 100 - s.Enemies[0].Vital.CurrentHp;
        Check(hotDmg == 13,
            $"CrescentSpear expected exact damage=13 (calcBase=11 + extra=2 * starCards=1, no Var0Delta double-count), got {hotDmg}.");

        // Cross-check against live STS2
        Check(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(liveSpear, enemy)) == HotCombatOutcome.Ongoing,
            "CrescentSpear live PlayCard failed.");
        int liveDmg = 100 - enemy.CurrentHp;
        Check(liveDmg == 13, $"CrescentSpear live STS2 mismatch: expected dmg=13, got {liveDmg}.");

        RealCombatDriver.CleanupActiveRun();

        // Also verify HarmonicShield (v0.115.0 Fool BlockVar(5) + CalculatedBlockGains = 1 + MelodyCount):
        // modified Block (5 -> 7, Var1Delta=+2) and CalculationBase (1 -> 2, Var0Delta=+1) with 0 melodies
        // -> 2 independent gains of 7 Block = exact 14 Block.
        CombatState foolCombat = RealCombatDriver.StartCombat(
            loop,
            new CombatSetupSpec
            {
                CharacterId = "FOOL",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "HSHIELD1",
                ClearStarterDeck = true,
                ClearStarterRelics = true,
                PlayerMaxHp = 80,
                PlayerHp = 80,
                ExtraEnergy = 2,
                Cards = [new CardInjectionSpec("HARMONIC_SHIELD")],
            });

        Player foolPlayer = LocalContext.GetMe(foolCombat)!;
        HarmonicShield liveShield = foolPlayer.PlayerCombatState!.Hand.Cards.OfType<HarmonicShield>().Single();
        liveShield.DynamicVars.Block.UpgradeValueBy(2m);           // 5m -> 7m (Var1Delta = +2)
        liveShield.DynamicVars.CalculationBase.UpgradeValueBy(1m); // 1m -> 2m (Var0Delta = +1)

        HotRootBundle foolRoot = HotRootBuilder.BuildFromLive(foolCombat);
        CombatHotState fs = foolRoot.RootState;
        HotColdSidecar? fCold = foolRoot.RootCold;

        int shieldIdx = FindHandCardByEntry(in fs, foolRoot.Rules, "HARMONIC_SHIELD");
        HotCard shieldCard = fs.Cards[shieldIdx];
        HotCardDef shieldDef = foolRoot.Rules.Cards[shieldCard.CardDefId];
        Check(shieldDef.DefId == shieldDef.CanonicalDefId && shieldCard.Var0Delta == 1 && shieldCard.Var1Delta == 2,
            $"HarmonicShield expected canonical reuse with Var0Delta=1 Var1Delta=2, got DefId={shieldDef.DefId}/{shieldDef.CanonicalDefId} d0={shieldCard.Var0Delta} d1={shieldCard.Var1Delta}.");

        HotStepResult shieldStep = HotCombatEngine.Step(ref fs, ref fCold, foolRoot.Rules, scratch, HotAction.PlayCard(shieldIdx, -1));
        Check(shieldStep.Executed && !shieldStep.NeedsChoice, "HarmonicShield PlayCard failed in HotKernel.");
        Check(fs.Player.Block == 14, $"HarmonicShield expected Block=14 (2 independent gains of 7 Block at 0 melodies), got {fs.Player.Block}.");

        Check(RealCombatDriver.RunRealCombatAction(loop, foolCombat, RealCombatAction.PlayCard(liveShield)) == HotCombatOutcome.Ongoing,
            "HarmonicShield live PlayCard failed.");
        Check(foolPlayer.Creature.Block == 14, $"HarmonicShield live STS2 mismatch: expected Block=14, got {foolPlayer.Creature.Block}.");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static CombatState StartAeonglassCombat(
        MainLoopContext loop,
        string seed,
        int playerMaxHp,
        int playerHp,
        CardInjectionSpec[] extraCards,
        PowerInjectionSpec[]? initialPowers = null)
    {
        CombatState combat = RealCombatDriver.StartCombat(
            loop,
            new CombatSetupSpec
            {
                CharacterId = "SILENT",
                EncounterId = "AEONGLASS_BOSS",
                Seed = seed,
                Ascension = 0,
                ActIndex = 2,
                ClearStarterDeck = true,
                ClearStarterRelics = true,
                PlayerMaxHp = playerMaxHp,
                PlayerHp = playerHp,
                Cards = extraCards,
                InitialPowers = initialPowers ?? [],
            });
        Check(RealCombatDriver.GetLiveOutcome(combat) == HotCombatOutcome.Ongoing,
            $"Aeonglass setup ({seed}) ended unexpectedly: {RealCombatDriver.GetLiveOutcome(combat)}.");
        return combat;
    }

    private static Aeonglass GetAeonglass(CombatState combat)
    {
        Aeonglass? aeonglass = combat.Enemies.Select(static e => e.Monster).OfType<Aeonglass>().FirstOrDefault();
        Check(aeonglass != null, "Aeonglass monster not found in combat.");
        return aeonglass!;
    }

    private static void ForceMonsterMove(MonsterModel monster, string moveId)
    {
        MonsterMoveStateMachine? sm = monster.MoveStateMachine;
        Check(sm != null && sm.States.TryGetValue(moveId, out MonsterState? state) && state is MoveState,
            $"Monster {monster.Id.Entry} has no MoveState '{moveId}'.");
        monster.SetMoveImmediate((MoveState)sm!.States[moveId], forceTransition: true);
    }

    private static Wither AddWitherToHand(MainLoopContext loop, CombatState combat, Player player)
    {
        Wither wither = (Wither)combat.CreateCard(ModelDb.Card<Wither>(), player);
        Task<CardPileAddResult> addTask = CardPileCmd.AddGeneratedCardToCombat(wither, PileType.Hand, player);
        loop.RunUntilCompleted(addTask, TimeSpan.FromSeconds(10), "AddWitherToHand");
        loop.DrainPending();
        return wither;
    }

    private static int FindSingleWitherInHand(in CombatHotState state, HotRules rules)
    {
        int found = -1;
        for (int i = 0; i < state.HandCount; i++)
        {
            if (rules.Cards[state.Cards[i].CardDefId].CardId == HotCustomCardId.Wither)
            {
                Check(found < 0, "Expected exactly 1 Wither in hand, found multiple.");
                found = i;
            }
        }
        Check(found >= 0, "Expected 1 Wither in hand, found none.");
        return found;
    }

    private static int CountWithersInHand(in CombatHotState state, HotRules rules)
    {
        int count = 0;
        for (int i = 0; i < state.HandCount; i++)
        {
            if (rules.Cards[state.Cards[i].CardDefId].CardId == HotCustomCardId.Wither)
                count++;
        }
        return count;
    }

    private static int FindCardByDefId(in CombatHotState state, ushort defId)
    {
        for (int i = 0; i < state.TotalCardCount; i++)
        {
            if (state.Cards[i].CardDefId == defId)
                return i;
        }
        return -1;
    }

    private static int FindHandCardByEntry(in CombatHotState state, HotRules rules, string entry)
    {
        for (int i = 0; i < state.HandCount; i++)
        {
            ushort defId = state.Cards[i].CardDefId;
            if (defId < rules.Cards.Length && string.Equals(rules.Cards[defId].Entry, entry, StringComparison.Ordinal))
                return i;
        }
        throw new InvalidOperationException($"Hand does not contain expected card '{entry}'.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

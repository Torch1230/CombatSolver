using System.Diagnostics;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;

namespace OfflineSearchHarness;

/// <summary>
/// Targeted live-<c>sts2.dll</c> regression suite (<c>--verify-r5-harness</c>) covering all
/// Codex-approved Pre-R5 OfflineSearchHarness data-contract fixes:
/// 1. A.1 ROYAL_POISON opening HP / root HP / opening_gross_hp_loss / hp_loss on 0-combat-damage win;
/// 2. A.1 ROYAL_POISON + BATH_TOWEL at full HP preserving opening_gross_hp_loss == 4;
/// 3. R2-Q1 + A.5 TOXIC_EGG / MOLTEN_EGG / FROZEN_EGG / FRESNEL_LENS deck restoration without mutating
///    pre-existing cards, plus native enchant-before-upgrade restoration (SOULS_POWER on Mirage+);
/// 4. A.2 PUMPKIN_CANDLE fresh-pickup default (KindleCount == 5) and explicit-zero precedence over Relics[];
/// 5. A.3 DELICATE_FROND pre-entry slot-preserving belt + exact PotionSlotCount (including shrink);
/// 6. R1-Q4 + A.4 full 4-tuple resolved_deck (EnchantmentAmount) + MAD_SCIENCE 9-variant explicit & synthetic;
/// 7. R1-Q4 + A.4 GOOPY post-combat EnchantmentAmount writeback & ImprovementPower post-combat upgrade writeback.
/// </summary>
internal static class R5HarnessRegressionChecks
{
    private sealed record CheckOutcome(string Name, bool Passed, long ElapsedMs, string? Error);

    private static string ResolveRepoRoot()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));

    public static int Run(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"--verify-r5-harness 不接受额外参数：{string.Join(" ", args)}");
            return 2;
        }

        Stopwatch totalSw = Stopwatch.StartNew();
        Console.WriteLine("=== --verify-r5-harness ===");

        HarnessLog.TraceInit = false;
        HarnessLog.VerboseGameLog = false;
        HarnessLog.Language = "eng";

        string repoRoot = ResolveRepoRoot();
        string workspaceDir = Path.Combine(repoRoot, ".local", "offline-harness");
        string logDir = Path.Combine(workspaceDir, "r5-harness-regressions");
        Directory.CreateDirectory(logDir);

        MainLoopContext loop = new();
        HarnessOptions modOptions = new()
        {
            Profile = "Low",
            MaxDegreeOfParallelism = 1,
            BudgetMilliseconds = 15_000,
            PotionPolicy = "Smart",
            SearchMode = "Coordinator",
            WorkspaceDirectory = workspaceDir,
            OutputDirectory = logDir,
        };

        List<CheckOutcome> outcomes = [];
        try
        {
            GameBootstrap.EnsureBootstrapped(loop, modOptions);

            RunCheck(outcomes, "1/RoyalPoisonOpeningHpAndGrossLoss",
                () => VerifyRoyalPoisonOpeningHpAndGrossLoss(loop, workspaceDir, logDir));
            RunCheck(outcomes, "2/RoyalPoisonPlusBathTowelOpeningGrossLoss",
                () => VerifyRoyalPoisonPlusBathTowelOpeningGrossLoss(loop, workspaceDir, logDir));
            RunCheck(outcomes, "3/EggsAndFresnelLensDeckRestoreAndSoulsPowerMiragePlus",
                () => VerifyDeckRestoreBeforeAcquisitionRelics(loop, workspaceDir, logDir));
            RunCheck(outcomes, "4/PumpkinCandleDefaultFiveAndExplicitZeroPrecedence",
                () => VerifyPumpkinCandleDefaultsAndExplicitZero(loop));
            RunCheck(outcomes, "5/DelicateFrondPreEntryBeltAndExactPotionSlotCount",
                () => VerifyDelicateFrondPreEntryBeltAndCapacity(loop, workspaceDir, logDir));
            RunCheck(outcomes, "6/ResolvedDeckFourTupleAndMadScienceNineVariants",
                () => VerifyResolvedDeckFourTupleAndMadScienceVariants(loop, workspaceDir, logDir));
            RunCheck(outcomes, "7/GoopyAndImprovementPostCombatDeckMutationWriteback",
                () => VerifyGoopyAndImprovementWriteback(loop, workspaceDir, logDir));

            int passed = outcomes.Count(static o => o.Passed);
            int failed = outcomes.Count - passed;
            Console.WriteLine();
            Console.WriteLine(failed == 0
                ? $"ALL --verify-r5-harness CHECKS PASSED: {passed}/{outcomes.Count} in {totalSw.ElapsedMilliseconds} ms"
                : $"--verify-r5-harness FAILED: {passed}/{outcomes.Count} passed, {failed} failed in {totalSw.ElapsedMilliseconds} ms");
            return failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] --verify-r5-harness: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
            BattleDamageTracker.Reset();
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
            BattleDamageTracker.Reset();
        }
    }

    // =========================================================================
    // 1. ROYAL_POISON at full HP (77/77): pre_entry_hp=77, root_hp=73,
    //    opening_gross_hp_loss=4, hp_loss=4, gross_hp_loss=4 on 0-combat-dmg win
    // =========================================================================
    private static void VerifyRoyalPoisonOpeningHpAndGrossLoss(MainLoopContext loop, string workspaceDir, string logDir)
    {
        CombatSetupSpec spec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5A1POIS",
            Ascension = 0,
            ActIndex = 0,
            PlayerMaxHp = 77,
            PlayerHp = 77,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Relics = ["ROYAL_POISON"],
            Cards =
            [
                new CardInjectionSpec("GRAND_FINALE", UpgradeLevel: 1),
            ],
        };

        string json = SpecBatchEvaluator.EvaluateSetupForVerification(
            loop, "r5_royal_poison", spec, workspaceDir, logDir, emitPostState: true);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement outcome = doc.RootElement.GetProperty("outcome");

        Check(outcome.GetProperty("hard_errors").GetInt32() == 0, $"Unexpected hard_error: {json}");
        Check(outcome.GetProperty("won").GetBoolean(), "Expected Turn-1 lethal win.");
        Check(outcome.GetProperty("has_pre_entry_boundary").GetBoolean(), "Expected has_pre_entry_boundary=true.");
        Check(outcome.GetProperty("pre_entry_hp").GetInt32() == 77, $"Expected pre_entry_hp=77, got {outcome.GetProperty("pre_entry_hp")}.");
        Check(outcome.GetProperty("pre_entry_max_hp").GetInt32() == 77, $"Expected pre_entry_max_hp=77, got {outcome.GetProperty("pre_entry_max_hp")}.");
        Check(outcome.GetProperty("start_hp").GetInt32() == 77, $"Expected start_hp=77, got {outcome.GetProperty("start_hp")}.");
        Check(outcome.GetProperty("root_hp").GetInt32() == 73, $"Expected root_hp=73 (77-4), got {outcome.GetProperty("root_hp")}.");
        Check(outcome.GetProperty("end_hp").GetInt32() == 73, $"Expected end_hp=73, got {outcome.GetProperty("end_hp")}.");
        Check(outcome.GetProperty("opening_gross_hp_loss").GetInt32() == 4, $"Expected opening_gross_hp_loss=4, got {outcome.GetProperty("opening_gross_hp_loss")}.");
        Check(outcome.GetProperty("hp_loss").GetInt32() == 4, $"Expected hp_loss=4, got {outcome.GetProperty("hp_loss")}.");
        Check(outcome.GetProperty("gross_hp_loss").GetInt32() == 4, $"Expected gross_hp_loss=4, got {outcome.GetProperty("gross_hp_loss")}.");
    }

    // =========================================================================
    // 2. ROYAL_POISON + BATH_TOWEL at full HP (77/77):
    //    -4 then +4 => root_hp=77, hp_loss=0, opening_gross_hp_loss=4, gross_hp_loss=4
    // =========================================================================
    private static void VerifyRoyalPoisonPlusBathTowelOpeningGrossLoss(MainLoopContext loop, string workspaceDir, string logDir)
    {
        CombatSetupSpec spec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5A1TOWL",
            Ascension = 0,
            ActIndex = 0,
            PlayerMaxHp = 77,
            PlayerHp = 77,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Relics = ["ROYAL_POISON", "BATH_TOWEL"],
            Cards =
            [
                new CardInjectionSpec("GRAND_FINALE", UpgradeLevel: 1),
            ],
        };

        string json = SpecBatchEvaluator.EvaluateSetupForVerification(
            loop, "r5_royal_poison_towel", spec, workspaceDir, logDir, emitPostState: true);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement outcome = doc.RootElement.GetProperty("outcome");

        Check(outcome.GetProperty("hard_errors").GetInt32() == 0, $"Unexpected hard_error: {json}");
        Check(outcome.GetProperty("won").GetBoolean(), "Expected Turn-1 lethal win.");
        Check(outcome.GetProperty("has_pre_entry_boundary").GetBoolean(), "Expected has_pre_entry_boundary=true.");
        Check(outcome.GetProperty("pre_entry_hp").GetInt32() == 77, $"Expected pre_entry_hp=77, got {outcome.GetProperty("pre_entry_hp")}.");
        Check(outcome.GetProperty("root_hp").GetInt32() == 77, $"Expected root_hp=77 after BathTowel heal, got {outcome.GetProperty("root_hp")}.");
        Check(outcome.GetProperty("end_hp").GetInt32() == 77, $"Expected end_hp=77, got {outcome.GetProperty("end_hp")}.");
        Check(outcome.GetProperty("opening_gross_hp_loss").GetInt32() == 4, $"Expected opening_gross_hp_loss=4 (not 0!), got {outcome.GetProperty("opening_gross_hp_loss")}.");
        Check(outcome.GetProperty("hp_loss").GetInt32() == 0, $"Expected net hp_loss=0, got {outcome.GetProperty("hp_loss")}.");
        Check(outcome.GetProperty("gross_hp_loss").GetInt32() == 4, $"Expected gross_hp_loss=4, got {outcome.GetProperty("gross_hp_loss")}.");
    }

    // =========================================================================
    // 3. TOXIC_EGG / MOLTEN_EGG / FROZEN_EGG / FRESNEL_LENS must NOT mutate
    //    pre-existing deck cards; SOULS_POWER on Mirage+ must reconstruct cleanly
    // =========================================================================
    private static void VerifyDeckRestoreBeforeAcquisitionRelics(MainLoopContext loop, string workspaceDir, string logDir)
    {
        CombatSetupSpec spec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5EGGFL1",
            Ascension = 0,
            ActIndex = 0,
            PlayerMaxHp = 70,
            PlayerHp = 70,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Relics = ["TOXIC_EGG", "MOLTEN_EGG", "FROZEN_EGG", "FRESNEL_LENS"],
            Cards =
            [
                new CardInjectionSpec("DEFEND_SILENT", UpgradeLevel: 0),
                new CardInjectionSpec("BACKFLIP", UpgradeLevel: 0),
                new CardInjectionSpec("STRIKE_SILENT", UpgradeLevel: 0),
                new CardInjectionSpec("FOOTWORK", UpgradeLevel: 0),
                new CardInjectionSpec("MIRAGE", UpgradeLevel: 1, EnchantmentId: "SOULS_POWER", EnchantmentAmount: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
            ],
        };

        string json = SpecBatchEvaluator.EvaluateSetupForVerification(
            loop, "r5_deck_restore", spec, workspaceDir, logDir, emitPostState: false);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement outcome = doc.RootElement.GetProperty("outcome");
        Check(outcome.GetProperty("hard_errors").GetInt32() == 0, $"Unexpected hard_error: {json}");

        JsonElement deck = doc.RootElement.GetProperty("resolved_deck");
        Check(deck.GetArrayLength() == 9, $"Expected 9 cards in resolved_deck, got {deck.GetArrayLength()}.");

        void AssertPlainUnupgraded(int idx, string expectedId)
        {
            JsonElement c = deck[idx];
            string cid = c.GetProperty("card_id").GetString() ?? "";
            int upg = c.GetProperty("upgrade_level").GetInt32();
            bool hasEnch = c.TryGetProperty("enchantment_id", out JsonElement eEl) && eEl.ValueKind != JsonValueKind.Null;
            int eAmt = c.GetProperty("enchantment_amount").GetInt32();
            Check(cid == expectedId && upg == 0 && !hasEnch && eAmt == 0,
                $"Card[{idx}] expected plain unupgraded {expectedId}, got {c.GetRawText()}.");
        }

        AssertPlainUnupgraded(0, "DEFEND_SILENT");
        AssertPlainUnupgraded(1, "BACKFLIP");
        AssertPlainUnupgraded(2, "STRIKE_SILENT");
        AssertPlainUnupgraded(3, "FOOTWORK");

        JsonElement mirage = deck[4];
        Check(mirage.GetProperty("card_id").GetString() == "MIRAGE"
            && mirage.GetProperty("upgrade_level").GetInt32() == 1
            && mirage.GetProperty("enchantment_id").GetString() == "SOULS_POWER"
            && mirage.GetProperty("enchantment_amount").GetInt32() == 1,
            $"Expected MIRAGE+ with SOULS_POWER(1), got {mirage.GetRawText()}.");
    }

    // =========================================================================
    // 4. PUMPKIN_CANDLE default=5 in Relics[] and RelicSpecs[], explicit 0 takes
    //    precedence even when PUMPKIN_CANDLE is also present in Relics[]
    // =========================================================================
    private static void VerifyPumpkinCandleDefaultsAndExplicitZero(MainLoopContext loop)
    {
        // 4A: ID-only in Relics[] -> KindleCount == 5, +1 max energy (4)
        {
            CombatSetupSpec spec = new()
            {
                CharacterId = "SILENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "R5CNDL01",
                ClearStarterRelics = true,
                Relics = ["PUMPKIN_CANDLE"],
            };
            CombatState combat = RealCombatDriver.StartCombat(loop, spec);
            Player player = LocalContext.GetMe(combat)!;
            PumpkinCandle candle = player.Relics.OfType<PumpkinCandle>().Single();
            Check(candle.KindleCount == 5, $"4A expected KindleCount=5, got {candle.KindleCount}.");
            Check(candle.Status == RelicStatus.Normal, $"4A expected RelicStatus.Normal, got {candle.Status}.");
            Check(player.PlayerCombatState!.MaxEnergy == 4, $"4A expected MaxEnergy=4 (+1 from Candle), got {player.PlayerCombatState.MaxEnergy}.");
            RealCombatDriver.CleanupActiveRun();
        }

        // 4B: Structured RelicSpecs without KindleCount -> KindleCount == 5
        {
            CombatSetupSpec spec = new()
            {
                CharacterId = "SILENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "R5CNDL02",
                ClearStarterRelics = true,
                RelicSpecs = [new RelicInjectionSpec("PUMPKIN_CANDLE")],
            };
            CombatState combat = RealCombatDriver.StartCombat(loop, spec);
            Player player = LocalContext.GetMe(combat)!;
            PumpkinCandle candle = player.Relics.OfType<PumpkinCandle>().Single();
            Check(candle.KindleCount == 5, $"4B expected KindleCount=5, got {candle.KindleCount}.");
            Check(player.PlayerCombatState!.MaxEnergy == 4, $"4B expected MaxEnergy=4, got {player.PlayerCombatState.MaxEnergy}.");
            RealCombatDriver.CleanupActiveRun();
        }

        // 4C: Explicit KindleCount = 0 in RelicSpecs + overlapping "PUMPKIN_CANDLE" in Relics[] -> stays 0 (+0 energy)
        {
            CombatSetupSpec spec = new()
            {
                CharacterId = "SILENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "R5CNDL03",
                ClearStarterRelics = true,
                Relics = ["PUMPKIN_CANDLE"],
                RelicSpecs =
                [
                    new RelicInjectionSpec(
                        "PUMPKIN_CANDLE",
                        IntegerMembers: new Dictionary<string, int>(StringComparer.Ordinal) { ["KindleCount"] = 0 }),
                ],
            };
            CombatState combat = RealCombatDriver.StartCombat(loop, spec);
            Player player = LocalContext.GetMe(combat)!;
            PumpkinCandle[] candles = player.Relics.OfType<PumpkinCandle>().ToArray();
            Check(candles.Length == 1, $"4C expected exactly 1 PumpkinCandle instance, got {candles.Length}.");
            Check(candles[0].KindleCount == 0, $"4C expected explicit KindleCount=0 to take precedence, got {candles[0].KindleCount}.");
            Check(candles[0].Status == RelicStatus.Disabled, $"4C expected RelicStatus.Disabled, got {candles[0].Status}.");
            Check(player.PlayerCombatState!.MaxEnergy == 3, $"4C expected MaxEnergy=3 (spent Candle gives +0), got {player.PlayerCombatState.MaxEnergy}.");
        }
    }

    // =========================================================================
    // 5. DELICATE_FROND pre-entry slot-preserving belt + exact PotionSlotCount
    // =========================================================================
    private static void VerifyDelicateFrondPreEntryBeltAndCapacity(MainLoopContext loop, string workspaceDir, string logDir)
    {
        // Ascension 0 starts with 3 slots; explicitly requesting PotionSlotCount=2 must shrink to 2,
        // pre_entry_potions must be [null, null], and resolved_potions must have 2 potions filled by DelicateFrond.
        CombatSetupSpec spec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5FRND01",
            Ascension = 0,
            ActIndex = 0,
            PlayerMaxHp = 70,
            PlayerHp = 70,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Relics = ["DELICATE_FROND"],
            PotionSlotCount = 2,
            Potions = [],
            Cards =
            [
                new CardInjectionSpec("GRAND_FINALE", UpgradeLevel: 1),
            ],
        };

        string json = SpecBatchEvaluator.EvaluateSetupForVerification(
            loop, "r5_delicate_frond", spec, workspaceDir, logDir,
            emitPostState: true, potionPolicy: SolverPotionPolicy.Disabled);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        JsonElement outcome = root.GetProperty("outcome");

        Check(outcome.GetProperty("hard_errors").GetInt32() == 0, $"Unexpected hard_error: {json}");
        Check(root.GetProperty("potion_slot_count").GetInt32() == 2,
            $"Expected row.potion_slot_count=2, got {root.GetProperty("potion_slot_count")}.");
        Check(outcome.GetProperty("potion_slot_count").GetInt32() == 2,
            $"Expected outcome.potion_slot_count=2, got {outcome.GetProperty("potion_slot_count")}.");

        JsonElement prePots = root.GetProperty("pre_entry_potions");
        Check(prePots.GetArrayLength() == 2
            && prePots[0].ValueKind == JsonValueKind.Null
            && prePots[1].ValueKind == JsonValueKind.Null,
            $"Expected pre_entry_potions=[null,null], got {prePots.GetRawText()}.");

        JsonElement resolvedPots = root.GetProperty("resolved_potions");
        Check(resolvedPots.GetArrayLength() == 2,
            $"Expected DelicateFrond to fill 2 resolved_potions, got {resolvedPots.GetRawText()}.");
    }

    // =========================================================================
    // 6. Full 4-tuple resolved_deck (EnchantmentAmount=3) + MAD_SCIENCE explicit
    //    Skill+Chaos & Power+Improvement + synthetic 9-variant reachability
    // =========================================================================
    private static void VerifyResolvedDeckFourTupleAndMadScienceVariants(MainLoopContext loop, string workspaceDir, string logDir)
    {
        CombatSetupSpec spec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5MADS01",
            Ascension = 0,
            ActIndex = 0,
            PlayerMaxHp = 70,
            PlayerHp = 70,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Cards =
            [
                new CardInjectionSpec("STRIKE_SILENT", UpgradeLevel: 1, EnchantmentId: "SHARP", EnchantmentAmount: 3),
                new CardInjectionSpec(
                    "MAD_SCIENCE",
                    UpgradeLevel: 1,
                    EnumMembers: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["TinkerTimeType"] = "Skill",
                        ["TinkerTimeRider"] = "Chaos",
                    }),
                new CardInjectionSpec(
                    "MAD_SCIENCE",
                    UpgradeLevel: 0,
                    EnumMembers: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["TinkerTimeType"] = "Power",
                        ["TinkerTimeRider"] = "Improvement",
                    }),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
            ],
        };

        string json = SpecBatchEvaluator.EvaluateSetupForVerification(
            loop, "r5_resolved_tuple", spec, workspaceDir, logDir, emitPostState: false);
        using JsonDocument doc = JsonDocument.Parse(json);
        Check(doc.RootElement.GetProperty("outcome").GetProperty("hard_errors").GetInt32() == 0,
            $"Unexpected hard_error: {json}");

        JsonElement deck = doc.RootElement.GetProperty("resolved_deck");
        JsonElement sharpStrike = deck[0];
        Check(sharpStrike.GetProperty("card_id").GetString() == "STRIKE_SILENT"
            && sharpStrike.GetProperty("upgrade_level").GetInt32() == 1
            && sharpStrike.GetProperty("enchantment_id").GetString() == "SHARP"
            && sharpStrike.GetProperty("enchantment_amount").GetInt32() == 3,
            $"Expected STRIKE_SILENT+ SHARP(3), got {sharpStrike.GetRawText()}.");

        JsonElement msChaos = deck[1];
        Check(msChaos.GetProperty("card_id").GetString() == "MAD_SCIENCE"
            && msChaos.GetProperty("upgrade_level").GetInt32() == 1
            && msChaos.GetProperty("enchantment_amount").GetInt32() == 0
            && msChaos.GetProperty("tinker_time_type").GetString() == "Skill"
            && msChaos.GetProperty("tinker_time_rider").GetString() == "Chaos",
            $"Expected MAD_SCIENCE+ Skill+Chaos, got {msChaos.GetRawText()}.");

        JsonElement msImpr = deck[2];
        Check(msImpr.GetProperty("card_id").GetString() == "MAD_SCIENCE"
            && msImpr.GetProperty("upgrade_level").GetInt32() == 0
            && msImpr.GetProperty("tinker_time_type").GetString() == "Power"
            && msImpr.GetProperty("tinker_time_rider").GetString() == "Improvement",
            $"Expected MAD_SCIENCE Power+Improvement, got {msImpr.GetRawText()}.");

        // Synthetic unannotated MAD_SCIENCE must cover all 9 legal pairs across card indices
        CardInjectionSpec[] synthCards = Enumerable.Range(0, 36)
            .Select(static _ => new CardInjectionSpec("MAD_SCIENCE"))
            .ToArray();
        CombatSetupSpec synthSpec = new()
        {
            CharacterId = "SILENT",
            EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
            Seed = "R5MADS9V",
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Cards = synthCards,
        };
        CombatState combat = RealCombatDriver.StartCombat(loop, synthSpec);
        Player player = LocalContext.GetMe(combat)!;
        HashSet<(CardType, TinkerTime.RiderEffect)> observed = player.Deck.Cards
            .OfType<MadScience>()
            .Select(static m => (m.TinkerTimeType, m.TinkerTimeRider))
            .ToHashSet();
        Check(observed.Count == 9, $"Expected all 9 synthetic MAD_SCIENCE variants, got {observed.Count}.");
        Check(observed.Contains((CardType.Skill, TinkerTime.RiderEffect.Chaos)), "Missing synthetic Skill+Chaos.");
        Check(observed.Contains((CardType.Power, TinkerTime.RiderEffect.Improvement)), "Missing synthetic Power+Improvement.");
    }

    // =========================================================================
    // 7. GOOPY EnchantmentAmount increment & ImprovementPower upgrade writeback
    // =========================================================================
    private static void VerifyGoopyAndImprovementWriteback(MainLoopContext loop, string workspaceDir, string logDir)
    {
        // 7A: GOOPY post-combat EnchantmentAmount writeback (2 -> 3)
        // FuzzyWurmCrawler has 55-57 HP and attacks for 4 on Turn 1.
        // Deck = [DEFEND_SILENT (GOOPY 2), BACKSTAB+ (15), BACKSTAB+ (15), STRIKE_SILENT+ (9), STRIKE_SILENT+ (9)]:
        // max T1 dmg = 48 < 55 (cannot kill T1), so 0-HP-loss line MUST play GOOPY Defend T1 and kill T2.
        {
            CombatSetupSpec goopySpec = new()
            {
                CharacterId = "SILENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "R5GOOPY1",
                Ascension = 0,
                ActIndex = 0,
                PlayerMaxHp = 70,
                PlayerHp = 70,
                ClearStarterDeck = true,
                ClearStarterRelics = true,
                Cards =
                [
                    new CardInjectionSpec("DEFEND_SILENT", UpgradeLevel: 0, EnchantmentId: "GOOPY", EnchantmentAmount: 2),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("STRIKE_SILENT", UpgradeLevel: 1),
                    new CardInjectionSpec("STRIKE_SILENT", UpgradeLevel: 1),
                ],
            };

            string json = SpecBatchEvaluator.EvaluateSetupForVerification(
                loop, "r5_goopy_writeback", goopySpec, workspaceDir, logDir, emitPostState: true);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement outcome = doc.RootElement.GetProperty("outcome");
            Check(outcome.GetProperty("hard_errors").GetInt32() == 0 && outcome.GetProperty("won").GetBoolean(),
                $"7A GOOPY fight did not win cleanly: {json}");

            JsonElement mutations = doc.RootElement.GetProperty("post_combat_state").GetProperty("deck_mutations");
            bool foundGoopy = false;
            foreach (JsonElement mut in mutations.EnumerateArray())
            {
                if (mut.GetProperty("deck_index").GetInt32() == 0
                    && mut.GetProperty("card_id").GetString() == "DEFEND_SILENT"
                    && mut.TryGetProperty("enchantment_id", out JsonElement eid)
                    && eid.GetString() == "GOOPY"
                    && mut.TryGetProperty("enchantment_amount", out JsonElement eamt)
                    && eamt.GetInt32() == 3)
                {
                    foundGoopy = true;
                    break;
                }
            }
            Check(foundGoopy,
                $"7A expected GOOPY deck_mutation (idx=0, DEFEND_SILENT, GOOPY, amount=3), got: {mutations.GetRawText()}");
        }

        // 7B: ImprovementPower post-combat generic card upgrade writeback (index 5 STRIKE_SILENT 0 -> 1)
        // Deck = [MAD_SCIENCE+ (Power+Improvement, Innate), 4x BACKSTAB+ (Innate, 0E, 15 dmg), STRIKE_SILENT].
        // All 5 Innate cards are drawn T1: playing MAD_SCIENCE+ (1E, growth credit) + 4x BACKSTAB+ (0E, 60 dmg)
        // wins Turn 1 with 0 damage and deterministically upgrades the sole upgradable card (index 5).
        {
            CombatSetupSpec imprSpec = new()
            {
                CharacterId = "SILENT",
                EncounterId = "FUZZY_WURM_CRAWLER_WEAK",
                Seed = "R5IMPRV1",
                Ascension = 0,
                ActIndex = 0,
                PlayerMaxHp = 70,
                PlayerHp = 70,
                ClearStarterDeck = true,
                ClearStarterRelics = true,
                Cards =
                [
                    new CardInjectionSpec(
                        "MAD_SCIENCE",
                        UpgradeLevel: 1,
                        EnumMembers: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["TinkerTimeType"] = "Power",
                            ["TinkerTimeRider"] = "Improvement",
                        }),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("BACKSTAB", UpgradeLevel: 1),
                    new CardInjectionSpec("STRIKE_SILENT", UpgradeLevel: 0),
                ],
            };

            string json = SpecBatchEvaluator.EvaluateSetupForVerification(
                loop, "r5_improvement_writeback", imprSpec, workspaceDir, logDir, emitPostState: true);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement outcome = doc.RootElement.GetProperty("outcome");
            Check(outcome.GetProperty("hard_errors").GetInt32() == 0 && outcome.GetProperty("won").GetBoolean(),
                $"7B Improvement fight did not win cleanly: {json}");

            JsonElement mutations = doc.RootElement.GetProperty("post_combat_state").GetProperty("deck_mutations");
            bool foundUpgrade = false;
            foreach (JsonElement mut in mutations.EnumerateArray())
            {
                if (mut.GetProperty("deck_index").GetInt32() == 5
                    && mut.GetProperty("card_id").GetString() == "STRIKE_SILENT"
                    && mut.TryGetProperty("upgrade_level", out JsonElement upg)
                    && upg.GetInt32() == 1)
                {
                    foundUpgrade = true;
                    break;
                }
            }
            Check(foundUpgrade,
                $"7B expected ImprovementPower deck_mutation (idx=5, STRIKE_SILENT, upgrade_level=1), got: {mutations.GetRawText()}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

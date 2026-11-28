using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class HotKernelChecks
{
    private static string ResolveRepoRoot()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));

    public static int RunLayoutChecks()
    {
        Console.WriteLine("=== --check-hot-layout ===");
        Stopwatch sw = Stopwatch.StartNew();

        // 1. Struct sizes, offsets & Phase 6 capacity limits validation
        CombatHotState.ValidateLayout();
        Check(CombatHotState.FixedCoreSize == 1128,
            $"Expected FixedCoreSize=1128, got {CombatHotState.FixedCoreSize}.");
        Check(HotLimits.MaxPowers == 96,
            $"Expected HotLimits.MaxPowers=96, got {HotLimits.MaxPowers}.");
        Check(HotLimits.MaxRelicStates == 64,
            $"Expected HotLimits.MaxRelicStates=64, got {HotLimits.MaxRelicStates}.");
        Check(HotLimits.MaxChoicesPerAction == 24,
            $"Expected HotLimits.MaxChoicesPerAction=24, got {HotLimits.MaxChoicesPerAction}.");
        Check(HotLimits.MaxPackedStateBytes == 17_256,
            $"Expected HotLimits.MaxPackedStateBytes=17256, got {HotLimits.MaxPackedStateBytes}.");
        int hotStructSize = System.Runtime.CompilerServices.Unsafe.SizeOf<CombatHotState>();
        Check(hotStructSize == 17_256,
            $"Expected sizeof(CombatHotState)=17256, got {hotStructSize}.");
        int potionMaskOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<CombatHotState>(
            nameof(CombatHotState.CombatGeneratedPotionMask));
        Check(potionMaskOffset == 182,
            $"Expected CombatGeneratedPotionMask offset=182, got {potionMaskOffset}.");
        Console.WriteLine(
            "[PASS] 1. CombatHotState.ValidateLayout() " +
            "(FixedCore=1128 B, Total=17256 B, MaxPowers=96, MaxRelicStates=64, MaxChoicesPerAction=24, CombatGeneratedPotionMask@182)");

        // 2. Populated 30-card state -> Pack -> Unpack -> Pack byte-identical + packed size check
        CombatHotState populated = BuildPopulated30CardState(uidOffset: 100, dirtyPadding: false);
        HotColdSidecar? cold = null;
        using PackedStateArena arena = new();

        int expectedSize = HotStatePacker.ComputePackedSize(in populated);
        Check(expectedSize is >= 2500 and <= 3200,
            $"Unexpected 30-card packed size: {expectedSize} B.");

        Span<byte> buf1 = arena.Reserve(expectedSize);
        int packedLen1 = HotStatePacker.Pack(ref populated, ref cold, buf1, canonicalize: true);
        Check(packedLen1 == expectedSize, $"Pack returned {packedLen1}, expected {expectedSize}.");
        HotStateHandle h1 = arena.CommitReserved(packedLen1);
        byte[] packed1 = arena.GetSpan(h1).ToArray();
        HotHash128 hash1 = HotHash.ComputeHash(packed1, cold);

        CombatHotState unpacked = default;
        HotStatePacker.Unpack(packed1, ref unpacked);
        HotColdSidecar? cold2 = cold;
        Span<byte> buf2 = arena.Reserve(expectedSize);
        int packedLen2 = HotStatePacker.Pack(ref unpacked, ref cold2, buf2, canonicalize: true);
        HotStateHandle h2 = arena.CommitReserved(packedLen2);
        byte[] packed2 = arena.GetSpan(h2).ToArray();
        HotHash128 hash2 = HotHash.ComputeHash(packed2, cold2);

        Check(packedLen1 == packedLen2 && packed1.AsSpan().SequenceEqual(packed2),
            "Pack -> Unpack -> Pack was NOT byte-identical.");
        Check(hash1 == hash2 && HotHash.PackedEquals(packed1, cold, packed2, cold2),
            "Pack -> Unpack -> Pack hash/PackedEquals mismatch.");
        Check(unpacked.CombatGeneratedPotionMask == 0b0000_0101,
            $"CombatGeneratedPotionMask did not survive Pack/Unpack: expected 0x0005, got 0x{unpacked.CombatGeneratedPotionMask:X4}.");

        // Verify CombatGeneratedPotionMask is an active non-padding field (mutating an active slot bit changes packed bytes + hash)
        CombatHotState mutatedMask = unpacked;
        mutatedMask.CombatGeneratedPotionMask = 0b0000_0001;
        HotColdSidecar? mutatedMaskCold = cold2;
        byte[] mutatedMaskPacked = new byte[expectedSize];
        int mutatedMaskLen = HotStatePacker.Pack(ref mutatedMask, ref mutatedMaskCold, mutatedMaskPacked, canonicalize: true);
        HotHash128 mutatedMaskHash = HotHash.ComputeHash(mutatedMaskPacked.AsSpan(0, mutatedMaskLen), mutatedMaskCold);
        Check(mutatedMaskLen == packedLen1
            && !packed1.AsSpan().SequenceEqual(mutatedMaskPacked.AsSpan(0, mutatedMaskLen))
            && mutatedMaskHash != hash1
            && !HotHash.PackedEquals(packed1, cold, mutatedMaskPacked.AsSpan(0, mutatedMaskLen), mutatedMaskCold),
            "CombatGeneratedPotionMask active-bit mutation was NOT detected by Pack/HotHash/PackedEquals.");
        Console.WriteLine($"[PASS] 2. Pack -> Unpack -> Pack byte-identical + CombatGeneratedPotionMask active-field check (30-card packed={packedLen1} B, hash={hash1})");

        // 3. CardUid canonicalization dedupe + explicit padding zeroing dedupe
        CombatHotState altUid = BuildPopulated30CardState(uidOffset: 500, dirtyPadding: true);
        HotColdSidecar? altCold = null;
        Span<byte> bufAlt = arena.Reserve(HotStatePacker.ComputePackedSize(in altUid));
        int packedLenAlt = HotStatePacker.Pack(ref altUid, ref altCold, bufAlt, canonicalize: true);
        HotStateHandle hAlt = arena.CommitReserved(packedLenAlt);
        byte[] packedAlt = arena.GetSpan(hAlt).ToArray();
        HotHash128 hashAlt = HotHash.ComputeHash(packedAlt, altCold);

        Check(packedLenAlt == packedLen1 && packed1.AsSpan().SequenceEqual(packedAlt),
            $"CardUid/padding canonicalization dedupe failed at first differing byte {FirstDiffByte(packed1, packedAlt)}.");
        Check(hashAlt == hash1 && HotHash.PackedEquals(packed1, cold, packedAlt, altCold),
            "Canonicalized states failed hash/PackedEquals equality.");
        Console.WriteLine("[PASS] 3. CardUid canonicalization + dirty-padding zeroing dedupe byte-identical");

        // 4. Automated byte-flip mutation test across EVERY byte in packed buffer + non-padding verification
        HashSet<int> paddingOffsets = ComputePaddingAndUnusedOffsets(in populated);
        byte[] mutated = new byte[packed1.Length];
        int totalBytesTested = 0;
        int nonPaddingTested = 0;
        for (int i = 0; i < packed1.Length; i++)
        {
            Buffer.BlockCopy(packed1, 0, mutated, 0, packed1.Length);
            mutated[i] ^= 0xFF;

            HotHash128 mutHash = HotHash.ComputeHash(mutated, null);
            bool mutEq = HotHash.PackedEquals(packed1, null, mutated, null);
            Check(mutHash != hash1, $"HotHash.ComputeHash FAILED to detect 0xFF byte flip at offset {i}.");
            Check(!mutEq, $"HotHash.PackedEquals FAILED to detect 0xFF byte flip at offset {i}.");

            mutated[i] = (byte)(packed1[i] ^ 0x01);
            HotHash128 bitHash = HotHash.ComputeHash(mutated, null);
            bool bitEq = HotHash.PackedEquals(packed1, null, mutated, null);
            Check(bitHash != hash1, $"HotHash.ComputeHash FAILED to detect 0x01 bit flip at offset {i}.");
            Check(!bitEq, $"HotHash.PackedEquals FAILED to detect 0x01 bit flip at offset {i}.");

            totalBytesTested++;
            if (!paddingOffsets.Contains(i))
                nonPaddingTested++;
        }

        // Cold sidecar mutation check
        HotColdSidecar sidecarA = new(
            DecimalVars: [new HotDecimalVarEntry(1, 3.5m)],
            MonsterLogs: [new HotMonsterStateLogOverflow(0, [1, 2, 3])]);
        HotColdSidecar sidecarB = new(
            DecimalVars: [new HotDecimalVarEntry(1, 3.75m)],
            MonsterLogs: [new HotMonsterStateLogOverflow(0, [1, 2, 3])]);
        HotHash128 scHashA = HotHash.ComputeHash(packed1, sidecarA);
        HotHash128 scHashB = HotHash.ComputeHash(packed1, sidecarB);
        Check(scHashA != hash1 && scHashA != scHashB && !HotHash.PackedEquals(packed1, sidecarA, packed1, sidecarB),
            "Cold sidecar mutation was not detected by HotHash/PackedEquals.");
        Console.WriteLine(
            $"[PASS] 4. Automated byte-flip mutation test: {totalBytesTested}/{packed1.Length} total bytes " +
            $"({nonPaddingTested} non-padding bytes, 0xFF & 0x01 flips) + cold sidecar 100% detected");

        // 5. HotRng 1,000-draw + UnstableShuffle bit-exact parity vs MegaCrit.Sts2.Core.Random.Rng
        VerifyHotRngParity();
        Console.WriteLine("[PASS] 5. HotRng 1,000-draw + UnstableShuffle bit-exact parity vs STS2 Rng");

        // 6. HotPiles zero-copy DrawTopToHand, MoveCard slice rotation, Add/Remove, ShuffleDiscardIntoDraw
        VerifyHotPiles();
        Console.WriteLine("[PASS] 6. HotPiles DrawTopToHand, MoveCard, Add/Remove, ShuffleDiscardIntoDraw (0 B alloc)");

        // 7. HotCostModifiers inline merge, overflow, expiration
        VerifyHotCostModifiers();
        Console.WriteLine("[PASS] 7. HotCostModifiers inline merge, >4 cold overflow, turn-end & after-play expiration");

        // 8. End-turn risk CapabilityMiss StateKey fallback vs NativeChoiceSession.SelectPlannedCard cross-path parity
        VerifyEndTurnRiskStateKeyFallbackParity();
        Console.WriteLine("[PASS] 8. End-turn risk StateKey fallback parity & fail-closed divergence guard (UID 42 across fallback & deployment)");

        Console.WriteLine($"ALL --check-hot-layout CHECKS PASSED in {sw.ElapsedMilliseconds} ms");
        return 0;
    }

    private static void VerifyEndTurnRiskStateKeyFallbackParity()
    {
        Check(
            !RustKernelWireValidator.TryParseEndTurnRiskResponseBytes(
                Encoding.UTF8.GetBytes(
                    """{"abiVersion":1,"outcome":"CapabilityMiss","failureCode":"choice_state_key_fallback","error":"divergent duplicate"}"""),
                expectedHpBefore: 70,
                out _,
                out _,
                out _,
                out _,
                out _,
                out string? fallbackReason,
                out bool isContractViolation)
            && !isContractViolation
            && fallbackReason!.StartsWith("CapabilityMiss:choice_state_key_fallback:", StringComparison.Ordinal),
            "Native choice_state_key_fallback CapabilityMiss must trigger C# fallback cleanly without corrupting bridge.");

        HotRules rules = BuildStateKeyFallbackTestRules();
        CombatHotState root = default;
        root.CombatFlags = HotCombatFlags.IsInProgress | HotCombatFlags.PlayerHooksActive;
        root.CurrentSide = HotCombatSide.Player;
        root.PlayerPhase = (byte)PlayerTurnPhase.Play;
        root.RoundNumber = 1;
        root.PlayerTurnNumber = 1;
        root.MaxHandSize = 10;
        root.Energy = 3;
        root.Player = new HotCreature
        {
            CombatId = 1,
            CurrentHp = 70,
            MaxHp = 70,
            Flags = HotCreatureFlags.Alive,
            SlotIdx = 0,
        };
        root.EnemyCount = 1;
        root.RosterCount = 1;
        root.ActiveEnemyRoster[0] = 0;
        root.Enemies[0] = new HotEnemy
        {
            Vital = new HotCreature
            {
                CombatId = 2,
                CurrentHp = 50,
                MaxHp = 50,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                SlotIdx = 3,
            },
            MonsterDefId = 1,
            CurrentMoveNode = 0,
            Flags = HotEnemyFlags.Awake,
        };
        root.PowerCount = 1;
        root.Powers[0] = new HotPower
        {
            PowerDefId = 1,
            OwnerSlot = 0,
            ApplierSlot = 0,
            TargetSlot = 0xFF,
            Amount = 1,
        };
        root.ActiveHookMask = (ulong)HotHookMask.AfterAutoPostPlay;
        for (int r = 0; r < HotLimits.MaxRngStreams; r++)
            root.Rng[r] = HotRng.CreateFromSeed((ulong)(900 + r));

        HotColdSidecar? cold = null;
        root.HandCount = 3;
        root.Cards[0] = new HotCard
        {
            CardDefId = 1,
            CardUid = 40,
            BaseEnergyCost = 0,
            BaseStarCost = -1,
            BaseReplayCount = 0,
        };
        root.Cards[1] = new HotCard
        {
            CardDefId = 2,
            CardUid = 41,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 1,
        };
        root.Cards[2] = new HotCard
        {
            CardDefId = 2,
            CardUid = 42,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 2,
        };

        string key41 = HotContinuationStamp.FormatChoiceCardKey(in root.Cards[1], cold, rules);
        string key42 = HotContinuationStamp.FormatChoiceCardKey(in root.Cards[2], cold, rules);
        Check(!string.Equals(key41, key42, StringComparison.Ordinal),
            "Distinct BaseReplayCount copies must produce distinct StateKeys.");

        var tokenFor42 = new PlanCardToken(
            CardId: "STRIKE_SILENT",
            UpgradeLevel: 0,
            StateKey: key42,
            SourceOccurrence: 0,
            OptionOccurrence: 0,
            Title: "Strike");

        // 1. Both HotEndTurnRiskEvaluator fallback and NativeChoiceSession deployment resolve the second copy (UID 42 / option 2).
        Check(
            HotEndTurnRiskEvaluator.TryResolveChoiceToken(
                in root,
                cold,
                rules,
                HotChoiceKind.HandCard,
                tokenFor42,
                out HotChoiceSelection riskSel)
            && riskSel.CardUidOrIndex == 42,
            $"HotEndTurnRiskEvaluator.TryResolveChoiceToken expected UID 42 via StateKey, got UID {riskSel.CardUidOrIndex}.");

        var optFirst = new MegaCrit.Sts2.Core.Models.Cards.StrikeSilent();
        var optSecond = new MegaCrit.Sts2.Core.Models.Cards.StrikeSilent();
        var deployReq = new NativeChoiceRequest(
            Sequence: 1,
            Surface: NativeChoiceSurfaceKind.Hand,
            Player: null!,
            Options: [optFirst, optSecond],
            ObservedOptions:
            [
                new NativeChoiceObservedOption("STRIKE_SILENT", 0, key41),
                new NativeChoiceObservedOption("STRIKE_SILENT", 0, key42),
            ],
            MinSelect: 0,
            MaxSelect: 1,
            RequiresSurface: false,
            CanSkip: true,
            RequireManualConfirmation: false,
            SourceId: "PURITY",
            SourcePile: PileType.Hand);
        var deployCard = NativeChoiceSession.SelectPlannedCard(
            tokenFor42,
            deployReq,
            useObservedIdentity: true,
            alreadySelected: []);
        Check(ReferenceEquals(deployCard, optSecond),
            "NativeChoiceSession.SelectPlannedCard expected second option matching key42.");

        // 2. End-to-end HotEndTurnRiskEvaluator.EvaluateHotState (SimpletonPower -> Purity) exhausts UID 42 rather than UID 41.
        CombatHotState evalState = root;
        HotColdSidecar? evalCold = cold;
        var choicesFor42 = new[]
        {
            new PlanCardChoice(
                PlanChoiceEffect.Exhaust,
                PileType.Hand,
                [tokenFor42],
                SourceId: "PURITY",
                Timing: PlanChoiceTiming.PlayerTurnEnd),
        };
        LiveEndTurnRiskProjection proj = HotEndTurnRiskEvaluator.EvaluateHotState(
            ref evalState,
            ref evalCold,
            rules,
            choicesFor42);
        Check(proj.HpLost == 4 && proj.HpAfter == 66 && !proj.PlayerDead,
            $"Unexpected end-turn risk projection: {proj}");
        Check(HotCombatEngine.FindCardIndexByUid(in evalState, HotPileKind.Exhaust, 42) >= 0,
            "UID 42 must be exhausted by Purity during fallback risk evaluation.");
        Check(HotCombatEngine.FindCardIndexByUid(in evalState, HotPileKind.Exhaust, 41) < 0,
            "UID 41 must remain unexhausted when StateKey selects UID 42.");

        // 3. Drifted StateKey or missing StateKey among distinct duplicates fails closed and throws so FullAuto pauses.
        var driftedToken = tokenFor42 with { StateKey = key42.Replace("|replay=2:0|", "|replay=3:0|", StringComparison.Ordinal) };
        Check(
            !HotEndTurnRiskEvaluator.TryResolveChoiceToken(in root, cold, rules, HotChoiceKind.HandCard, driftedToken, out _),
            "Drifted StateKey among distinct duplicate copies must return false.");

        var emptyKeyToken = tokenFor42 with { StateKey = string.Empty };
        Check(
            !HotEndTurnRiskEvaluator.TryResolveChoiceToken(in root, cold, rules, HotChoiceKind.HandCard, emptyKeyToken, out _),
            "Empty StateKey among distinct duplicate copies must return false.");

        CombatHotState driftedState = root;
        HotColdSidecar? driftedCold = cold;
        bool driftedThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref driftedState,
                ref driftedCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [driftedToken],
                        SourceId: "PURITY",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            driftedThrew = true;
        }
        Check(driftedThrew, "Drifted StateKey in HotEndTurnRiskEvaluator.EvaluateHotState must throw to pause FullAuto.");

        // 4. Identical duplicate copies still reject contradictory (0,1) and missing (-1,-1) occurrences.
        CombatHotState identicalState = root;
        identicalState.Cards[2].BaseReplayCount = 1;
        string sharedKey = HotContinuationStamp.FormatChoiceCardKey(in identicalState.Cards[1], cold, rules);
        Check(
            !HotEndTurnRiskEvaluator.TryResolveChoiceToken(
                in identicalState,
                cold,
                rules,
                HotChoiceKind.HandCard,
                new PlanCardToken("STRIKE_SILENT", 0, sharedKey, 0, 1, "Strike"),
                out _),
            "Contradictory occurrence pair with non-matching key/occ among identical duplicates must return false.");
        Check(
            !HotEndTurnRiskEvaluator.TryResolveChoiceToken(
                in identicalState,
                cold,
                rules,
                HotChoiceKind.HandCard,
                new PlanCardToken("STRIKE_SILENT", 0, sharedKey, -1, -1, "Strike"),
                out _),
            "Missing occurrences among identical duplicates must return false.");

        // 5. Same pile & timing with wrong prompt SourceId must throw on both token and empty selection.
        CombatHotState wrongSourceState = root;
        HotColdSidecar? wrongSourceCold = cold;
        bool wrongSourceTokenThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref wrongSourceState,
                ref wrongSourceCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [tokenFor42],
                        SourceId: "STRIKE_SILENT",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            wrongSourceTokenThrew = true;
        }
        Check(wrongSourceTokenThrew,
            "Wrong prompt SourceId with valid StateKey token must throw InvalidOperationException.");

        CombatHotState wrongSourceEmptyState = root;
        HotColdSidecar? wrongSourceEmptyCold = cold;
        bool wrongSourceEmptyThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref wrongSourceEmptyState,
                ref wrongSourceEmptyCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [],
                        SourceId: "STRIKE_SILENT",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            wrongSourceEmptyThrew = true;
        }
        Check(wrongSourceEmptyThrew,
            "Wrong prompt SourceId with empty card selection must throw InvalidOperationException.");

        // 6. Successive optional MultiPick groups (Purity with BaseReplayCount=1 + 4x StrikeSilent UID 41..44).
        CombatHotState replayPurityState = root;
        replayPurityState.Cards[0].BaseReplayCount = 1;
        replayPurityState.HandCount = 5;
        replayPurityState.Cards[3] = new HotCard
        {
            CardDefId = 2,
            CardUid = 43,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 3,
        };
        replayPurityState.Cards[4] = new HotCard
        {
            CardDefId = 2,
            CardUid = 44,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 4,
        };

        string key43 = HotContinuationStamp.FormatChoiceCardKey(in replayPurityState.Cards[3], cold, rules);
        string key44 = HotContinuationStamp.FormatChoiceCardKey(in replayPurityState.Cards[4], cold, rules);
        var group1Choice = new PlanCardChoice(
            PlanChoiceEffect.Exhaust,
            PileType.Hand,
            [
                new PlanCardToken("STRIKE_SILENT", 0, key41, 0, 0, "Strike"),
                new PlanCardToken("STRIKE_SILENT", 0, key42, 1, 1, "Strike"),
                new PlanCardToken("STRIKE_SILENT", 0, key43, 2, 2, "Strike"),
            ],
            SourceId: "PURITY",
            Timing: PlanChoiceTiming.PlayerTurnEnd);
        var group2Choice = new PlanCardChoice(
            PlanChoiceEffect.Exhaust,
            PileType.Hand,
            [new PlanCardToken("STRIKE_SILENT", 0, key44, 0, 0, "Strike")],
            SourceId: "PURITY",
            Timing: PlanChoiceTiming.PlayerTurnEnd);

        CombatHotState validTwoGroupState = replayPurityState;
        HotColdSidecar? validTwoGroupCold = cold;
        LiveEndTurnRiskProjection twoGroupProj = HotEndTurnRiskEvaluator.EvaluateHotState(
            ref validTwoGroupState,
            ref validTwoGroupCold,
            rules,
            [group1Choice, group2Choice]);
        Check(twoGroupProj.HpLost == 4 && twoGroupProj.HpAfter == 66 && !twoGroupProj.PlayerDead,
            $"Unexpected two-group Purity projection: {twoGroupProj}");
        Check(
            HotCombatEngine.FindCardIndexByUid(in validTwoGroupState, HotPileKind.Exhaust, 41) >= 0
            && HotCombatEngine.FindCardIndexByUid(in validTwoGroupState, HotPileKind.Exhaust, 42) >= 0
            && HotCombatEngine.FindCardIndexByUid(in validTwoGroupState, HotPileKind.Exhaust, 43) >= 0
            && HotCombatEngine.FindCardIndexByUid(in validTwoGroupState, HotPileKind.Exhaust, 44) >= 0,
            "Valid two-group Purity plan must exhaust all four cards (UID 41..44).");

        CombatHotState missingSecondGroupState = replayPurityState;
        HotColdSidecar? missingSecondGroupCold = cold;
        bool missingSecondThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref missingSecondGroupState,
                ref missingSecondGroupCold,
                rules,
                [group1Choice]);
        }
        catch (InvalidOperationException)
        {
            missingSecondThrew = true;
        }
        Check(missingSecondThrew,
            "Plan omitting the second Purity choice group must throw InvalidOperationException.");

        CombatHotState badSecondGroupState = replayPurityState;
        HotColdSidecar? badSecondGroupCold = cold;
        bool badSecondThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref badSecondGroupState,
                ref badSecondGroupCold,
                rules,
                [
                    group1Choice,
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [],
                        SourceId: "STRIKE_SILENT",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            badSecondThrew = true;
        }
        Check(badSecondThrew,
            "Mismatched SourceId empty selection on the second Purity choice group must throw InvalidOperationException.");

        // 7. Production HotPlanMaterializer round-trips across multi-group & single-group identical/distinct Strike copies.
        SolverDisplayNames emptyNames = SolverDisplayNames.CreateEmpty();
        VerifyProductionMaterializedEndTurnPlan(
            in replayPurityState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 44, 2),
            ],
            [41, 42, 43, 44],
            "Replayable Purity + 4 distinct Strikes");

        CombatHotState replayIdenticalState = replayPurityState;
        replayIdenticalState.Cards[1].BaseReplayCount = 0;
        replayIdenticalState.Cards[2].BaseReplayCount = 0;
        replayIdenticalState.Cards[3].BaseReplayCount = 0;
        replayIdenticalState.Cards[4].BaseReplayCount = 0;
        VerifyProductionMaterializedEndTurnPlan(
            in replayIdenticalState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 44, 2),
            ],
            [41, 42, 43, 44],
            "Replayable Purity + 4 identical Strikes");

        CombatHotState singleDistinctState = root;
        singleDistinctState.HandCount = 4;
        singleDistinctState.Cards[3] = new HotCard
        {
            CardDefId = 2,
            CardUid = 43,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 3,
        };
        VerifyProductionMaterializedEndTurnPlan(
            in singleDistinctState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
            ],
            [41, 42, 43],
            "Single Purity + 3 distinct Strikes");

        CombatHotState singleIdenticalState = singleDistinctState;
        singleIdenticalState.Cards[1].BaseReplayCount = 0;
        singleIdenticalState.Cards[2].BaseReplayCount = 0;
        singleIdenticalState.Cards[3].BaseReplayCount = 0;
        VerifyProductionMaterializedEndTurnPlan(
            in singleIdenticalState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
            ],
            [41, 42, 43],
            "Single Purity + 3 identical Strikes");

        // 8. Same-group duplicate UID pick and contradictory second occurrence must throw.
        string threeSharedKey = HotContinuationStamp.FormatChoiceCardKey(in singleIdenticalState.Cards[1], cold, rules);
        CombatHotState dupPickState = singleIdenticalState;
        HotColdSidecar? dupPickCold = cold;
        bool dupPickThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref dupPickState,
                ref dupPickCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [
                            new PlanCardToken("STRIKE_SILENT", 0, threeSharedKey, 0, 0, "Strike"),
                            new PlanCardToken("STRIKE_SILENT", 0, threeSharedKey, 0, 0, "Strike"),
                        ],
                        SourceId: "PURITY",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            dupPickThrew = true;
        }
        Check(dupPickThrew,
            "Duplicate same-UID occurrence pair within a MultiPick group must throw InvalidOperationException.");

        CombatHotState contradictoryPickState = singleIdenticalState;
        HotColdSidecar? contradictoryPickCold = cold;
        bool contradictoryPickThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref contradictoryPickState,
                ref contradictoryPickCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.Exhaust,
                        PileType.Hand,
                        [
                            new PlanCardToken("STRIKE_SILENT", 0, threeSharedKey, 0, 0, "Strike"),
                            new PlanCardToken("STRIKE_SILENT", 0, threeSharedKey, 0, 1, "Strike"),
                        ],
                        SourceId: "PURITY",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            contradictoryPickThrew = true;
        }
        Check(contradictoryPickThrew,
            "Contradictory (0,1) second occurrence within a MultiPick group must throw InvalidOperationException.");

        // 9. DrawPile sorted prompt order vs raw pile order (Simpleton -> SecretWeapon choosing from 3 StrikeSilents).
        CombatHotState secretWeaponRoot = root;
        secretWeaponRoot.HandCount = 1;
        secretWeaponRoot.DrawCount = 3;
        secretWeaponRoot.Cards[0] = new HotCard
        {
            CardDefId = 3,
            CardUid = 40,
            BaseEnergyCost = 0,
            BaseStarCost = -1,
            BaseReplayCount = 0,
        };
        secretWeaponRoot.Cards[1] = new HotCard
        {
            CardDefId = 2,
            CardUid = 41,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 2,
        };
        secretWeaponRoot.Cards[2] = new HotCard
        {
            CardDefId = 2,
            CardUid = 42,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 0,
        };
        secretWeaponRoot.Cards[3] = new HotCard
        {
            CardDefId = 2,
            CardUid = 43,
            BaseEnergyCost = 1,
            BaseStarCost = -1,
            BaseReplayCount = 0,
        };

        VerifySecretWeaponDrawOrderCase(in secretWeaponRoot, cold, rules, emptyNames, pickUid: 43, expectedSrcOcc: 2, expectedOptOcc: 1, [41, 42]);
        VerifySecretWeaponDrawOrderCase(in secretWeaponRoot, cold, rules, emptyNames, pickUid: 42, expectedSrcOcc: 1, expectedOptOcc: 0, [41, 43]);
        VerifySecretWeaponDrawOrderCase(in secretWeaponRoot, cold, rules, emptyNames, pickUid: 41, expectedSrcOcc: 0, expectedOptOcc: 2, [42, 43]);

        CombatHotState badDrawOccState = secretWeaponRoot;
        HotColdSidecar? badDrawOccCold = cold;
        string keyDraw43 = HotContinuationStamp.FormatChoiceCardKey(in secretWeaponRoot.Cards[3], cold, rules);
        bool badDrawOccThrew = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(
                ref badDrawOccState,
                ref badDrawOccCold,
                rules,
                [
                    new PlanCardChoice(
                        PlanChoiceEffect.MoveToHand,
                        PileType.Draw,
                        [new PlanCardToken("STRIKE_SILENT", 0, keyDraw43, 1, 1, "Strike")],
                        SourceId: "SECRET_WEAPON",
                        Timing: PlanChoiceTiming.PlayerTurnEnd),
                ]);
        }
        catch (InvalidOperationException)
        {
            badDrawOccThrew = true;
        }
        Check(badDrawOccThrew,
            "Mismatched SecretWeapon DrawPile (srcOcc=1, optOcc=1) with valid key43 must throw InvalidOperationException.");

        // 10. Mixed-key and all-distinct candidates: production round-trips & strict rejection of duplicate/contradictory tokens.
        CombatHotState mixedKeyState = singleDistinctState;
        mixedKeyState.Cards[1].BaseReplayCount = 0;
        mixedKeyState.Cards[2].BaseReplayCount = 0;
        mixedKeyState.Cards[3].BaseReplayCount = 2;
        VerifyProductionMaterializedEndTurnPlan(
            in mixedKeyState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
            ],
            [41, 42, 43],
            "Single Purity + 3 mixed-key Strikes [41,42,43]");
        VerifyProductionMaterializedEndTurnPlan(
            in mixedKeyState,
            cold,
            rules,
            emptyNames,
            [
                new HotChoiceSelection(HotChoiceKind.HandCard, 42, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 43, 2),
                new HotChoiceSelection(HotChoiceKind.HandCard, 41, 2),
            ],
            [41, 42, 43],
            "Single Purity + 3 mixed-key Strikes [42,43,41]");

        string mixedSharedKey = HotContinuationStamp.FormatChoiceCardKey(in mixedKeyState.Cards[1], cold, rules);
        VerifyRejectedEndTurnChoices(
            in mixedKeyState,
            cold,
            rules,
            [
                new PlanCardChoice(
                    PlanChoiceEffect.Exhaust,
                    PileType.Hand,
                    [
                        new PlanCardToken("STRIKE_SILENT", 0, mixedSharedKey, 0, 0, "Strike"),
                        new PlanCardToken("STRIKE_SILENT", 0, mixedSharedKey, 0, 0, "Strike"),
                    ],
                    SourceId: "PURITY",
                    Timing: PlanChoiceTiming.PlayerTurnEnd),
            ],
            "Mixed-key duplicate (0,0) token must throw InvalidOperationException.");
        VerifyRejectedEndTurnChoices(
            in mixedKeyState,
            cold,
            rules,
            [
                new PlanCardChoice(
                    PlanChoiceEffect.Exhaust,
                    PileType.Hand,
                    [
                        new PlanCardToken("STRIKE_SILENT", 0, mixedSharedKey, 0, 0, "Strike"),
                        new PlanCardToken("STRIKE_SILENT", 0, mixedSharedKey, 0, 1, "Strike"),
                    ],
                    SourceId: "PURITY",
                    Timing: PlanChoiceTiming.PlayerTurnEnd),
            ],
            "Mixed-key contradictory (0,1) second token must throw InvalidOperationException.");

        string distinctKey41 = HotContinuationStamp.FormatChoiceCardKey(in singleDistinctState.Cards[1], cold, rules);
        string distinctKey42 = HotContinuationStamp.FormatChoiceCardKey(in singleDistinctState.Cards[2], cold, rules);
        VerifyRejectedEndTurnChoices(
            in singleDistinctState,
            cold,
            rules,
            [
                new PlanCardChoice(
                    PlanChoiceEffect.Exhaust,
                    PileType.Hand,
                    [
                        new PlanCardToken("STRIKE_SILENT", 0, distinctKey41, 0, 0, "Strike"),
                        new PlanCardToken("STRIKE_SILENT", 0, distinctKey42, 0, 1, "Strike"),
                    ],
                    SourceId: "PURITY",
                    Timing: PlanChoiceTiming.PlayerTurnEnd),
            ],
            "All-distinct contradictory (0,1) second token with key42 must throw InvalidOperationException.");
        VerifyRejectedEndTurnChoices(
            in singleDistinctState,
            cold,
            rules,
            [
                new PlanCardChoice(
                    PlanChoiceEffect.Exhaust,
                    PileType.Hand,
                    [
                        new PlanCardToken("STRIKE_SILENT", 0, distinctKey41, 0, 0, "Strike"),
                        new PlanCardToken("STRIKE_SILENT", 0, distinctKey41, 0, 0, "Strike"),
                    ],
                    SourceId: "PURITY",
                    Timing: PlanChoiceTiming.PlayerTurnEnd),
            ],
            "All-distinct duplicate (0,0) key41 token must throw InvalidOperationException.");
    }

    private static void VerifyRejectedEndTurnChoices(
        in CombatHotState initialState,
        HotColdSidecar? cold,
        HotRules rules,
        IReadOnlyList<PlanCardChoice> choices,
        string failureMessage)
    {
        CombatHotState probe = initialState;
        HotColdSidecar? probeCold = cold;
        bool threw = false;
        try
        {
            _ = HotEndTurnRiskEvaluator.EvaluateHotState(ref probe, ref probeCold, rules, choices);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Check(threw, failureMessage);
    }

    private static void VerifySecretWeaponDrawOrderCase(
        in CombatHotState initialState,
        HotColdSidecar? cold,
        HotRules rules,
        SolverDisplayNames emptyNames,
        ushort pickUid,
        int expectedSrcOcc,
        int expectedOptOcc,
        ushort[] expectedRemainingDrawUids)
    {
        HotChoiceSelection[] rawSelections = [new HotChoiceSelection(HotChoiceKind.DrawPile, pickUid, 2)];

        CombatHotState kernelState = initialState;
        HotColdSidecar? kernelCold = cold;
        HotExecScratch kernelScratch = new();
        int hpLostBefore = kernelState.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost];
        try
        {
            HotStepResult res = HotCombatEngine.StepEndTurnBeforePlayerStart(
                ref kernelState,
                ref kernelCold,
                rules,
                kernelScratch,
                rawSelections);
            Check(res.Executed && !res.NeedsChoice,
                $"SecretWeapon UID {pickUid}: expected kernel completion without remaining choices.");
        }
        finally
        {
            HotCombatEngine.ClearPendingChoiceUidFilters();
        }

        int kernelHpLost = Math.Max(0, kernelState.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] - hpLostBefore);
        int kernelHpAfter = kernelState.Player.CurrentHp;
        Check(kernelState.DrawCount == expectedRemainingDrawUids.Length,
            $"SecretWeapon UID {pickUid}: expected kernel DrawCount={expectedRemainingDrawUids.Length}, got {kernelState.DrawCount}.");
        for (int i = 0; i < expectedRemainingDrawUids.Length; i++)
        {
            ushort remUid = expectedRemainingDrawUids[i];
            Check(HotCombatEngine.FindCardIndexByUid(in kernelState, HotPileKind.Draw, remUid) >= 0,
                $"SecretWeapon UID {pickUid}: kernel missing expected remaining draw UID {remUid}.");
        }
        Check(HotCombatEngine.FindCardIndexByUid(in kernelState, HotPileKind.Draw, pickUid) < 0,
            $"SecretWeapon UID {pickUid}: picked UID unexpectedly remained in kernel DrawPile.");

        List<PlanCardChoice> materialized = HotPlanMaterializer.MaterializeChoicesForAction(
            in initialState,
            cold,
            rules,
            emptyNames,
            HotAction.EndTurn(),
            rawSelections,
            timingOverride: null);
        HotCombatEngine.ClearPendingChoiceUidFilters();
        Check(materialized.Count == 1 && materialized[0].Cards.Count == 1,
            $"SecretWeapon UID {pickUid}: unexpected materialized choice count.");
        PlanCardToken tok = materialized[0].Cards[0];
        Check(tok.SourceOccurrence == expectedSrcOcc && tok.OptionOccurrence == expectedOptOcc,
            $"SecretWeapon UID {pickUid}: expected materialized ({expectedSrcOcc},{expectedOptOcc}), got ({tok.SourceOccurrence},{tok.OptionOccurrence}).");

        CombatHotState evalState = initialState;
        HotColdSidecar? evalCold = cold;
        LiveEndTurnRiskProjection proj = HotEndTurnRiskEvaluator.EvaluateHotState(
            ref evalState,
            ref evalCold,
            rules,
            materialized);

        Check(proj.HpLost == kernelHpLost && proj.HpAfter == kernelHpAfter && !proj.PlayerDead,
            $"SecretWeapon UID {pickUid}: risk projection {proj} differed from kernel HpLost={kernelHpLost}, HpAfter={kernelHpAfter}.");
        Check(evalState.DrawCount == expectedRemainingDrawUids.Length,
            $"SecretWeapon UID {pickUid}: expected risk DrawCount={expectedRemainingDrawUids.Length}, got {evalState.DrawCount}.");
        for (int i = 0; i < expectedRemainingDrawUids.Length; i++)
        {
            ushort remUid = expectedRemainingDrawUids[i];
            Check(HotCombatEngine.FindCardIndexByUid(in evalState, HotPileKind.Draw, remUid) >= 0,
                $"SecretWeapon UID {pickUid}: risk evaluator missing expected remaining draw UID {remUid}.");
        }
        Check(HotCombatEngine.FindCardIndexByUid(in evalState, HotPileKind.Draw, pickUid) < 0,
            $"SecretWeapon UID {pickUid}: picked UID remained in risk DrawPile.");
    }

    private static void VerifyProductionMaterializedEndTurnPlan(
        in CombatHotState initialState,
        HotColdSidecar? cold,
        HotRules rules,
        SolverDisplayNames emptyNames,
        HotChoiceSelection[] rawSelections,
        ushort[] expectedExhaustedUids,
        string caseLabel)
    {
        CombatHotState kernelState = initialState;
        HotColdSidecar? kernelCold = cold;
        HotExecScratch kernelScratch = new();
        int hpLostBefore = kernelState.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost];
        try
        {
            HotStepResult kernelRes = HotCombatEngine.StepEndTurnBeforePlayerStart(
                ref kernelState,
                ref kernelCold,
                rules,
                kernelScratch,
                rawSelections);
            Check(kernelRes.Executed && !kernelRes.NeedsChoice,
                $"{caseLabel}: expected direct kernel execution without remaining choices.");
        }
        finally
        {
            HotCombatEngine.ClearPendingChoiceUidFilters();
        }

        int kernelHpLost = Math.Max(0, kernelState.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] - hpLostBefore);
        int kernelHpAfter = kernelState.Player.CurrentHp;
        Check(kernelState.ExhaustCount == expectedExhaustedUids.Length,
            $"{caseLabel}: expected kernel ExhaustCount={expectedExhaustedUids.Length}, got {kernelState.ExhaustCount}.");
        for (int i = 0; i < expectedExhaustedUids.Length; i++)
        {
            ushort uid = expectedExhaustedUids[i];
            Check(HotCombatEngine.FindCardIndexByUid(in kernelState, HotPileKind.Exhaust, uid) >= 0,
                $"{caseLabel}: kernel did not exhaust UID {uid}.");
        }

        List<PlanCardChoice> materializedPlan = HotPlanMaterializer.MaterializeChoicesForAction(
            in initialState,
            cold,
            rules,
            emptyNames,
            HotAction.EndTurn(),
            rawSelections,
            timingOverride: null);
        HotCombatEngine.ClearPendingChoiceUidFilters();

        CombatHotState evalState = initialState;
        HotColdSidecar? evalCold = cold;
        LiveEndTurnRiskProjection proj = HotEndTurnRiskEvaluator.EvaluateHotState(
            ref evalState,
            ref evalCold,
            rules,
            materializedPlan);

        Check(proj.HpLost == kernelHpLost && proj.HpAfter == kernelHpAfter && !proj.PlayerDead,
            $"{caseLabel}: risk projection {proj} differed from kernel HpLost={kernelHpLost}, HpAfter={kernelHpAfter}.");
        Check(evalState.ExhaustCount == expectedExhaustedUids.Length,
            $"{caseLabel}: expected risk ExhaustCount={expectedExhaustedUids.Length}, got {evalState.ExhaustCount}.");
        for (int i = 0; i < expectedExhaustedUids.Length; i++)
        {
            ushort uid = expectedExhaustedUids[i];
            Check(HotCombatEngine.FindCardIndexByUid(in evalState, HotPileKind.Exhaust, uid) >= 0,
                $"{caseLabel}: HotEndTurnRiskEvaluator did not exhaust UID {uid}.");
        }
    }

    private static HotRules BuildStateKeyFallbackTestRules()
    {
        var cards = new HotCardDef[]
        {
            new()
            {
                DefId = 0,
                CanonicalDefId = 0,
                Entry = string.Empty,
                Type = CardType.None,
                Target = TargetType.None,
                BaseCost = 0,
                UpgradedCost = 0,
                BaseStarCost = -1,
                BaseKeywords = 0,
                BaseDamage = 0,
                UpgradedDamage = 0,
                BaseBlock = 0,
                UpgradedBlock = 0,
                BaseMagic = 0,
                UpgradedMagic = 0,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = 0,
                OpStart = 0,
                OpCount = 0,
                CalcVarKind = 0,
                CustomHandlerId = 0,
                OrderedVarNames = [],
                BaseVarValues = [],
                UpgradedVarValues = [],
                IsAllowedInBlitz = true,
            },
            new()
            {
                DefId = 1,
                CanonicalDefId = 1,
                CardId = HotCustomCardId.Purity,
                CustomCardId = HotCustomCardId.Purity,
                Entry = "PURITY",
                Type = CardType.Skill,
                Target = TargetType.Self,
                BaseCost = 0,
                UpgradedCost = 0,
                BaseStarCost = -1,
                BaseKeywords = 0,
                BaseDamage = 0,
                UpgradedDamage = 0,
                BaseBlock = 0,
                UpgradedBlock = 0,
                BaseMagic = 3,
                UpgradedMagic = 5,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = 0,
                OpStart = 0,
                OpCount = 0,
                CalcVarKind = 0,
                CustomHandlerId = (ushort)HotCustomCardId.Purity,
                OrderedVarNames = ["Cards"],
                BaseVarValues = [3m],
                UpgradedVarValues = [5m],
                IsAllowedInBlitz = true,
            },
            new()
            {
                DefId = 2,
                CanonicalDefId = 2,
                CardId = HotCustomCardId.StrikeSilent,
                CustomCardId = HotCustomCardId.StrikeSilent,
                Entry = "STRIKE_SILENT",
                Type = CardType.Attack,
                Target = TargetType.AnyEnemy,
                BaseCost = 1,
                UpgradedCost = 1,
                BaseStarCost = -1,
                BaseKeywords = 0,
                BaseDamage = 6,
                UpgradedDamage = 9,
                BaseBlock = 0,
                UpgradedBlock = 0,
                BaseMagic = 0,
                UpgradedMagic = 0,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = 0,
                OpStart = 0,
                OpCount = 0,
                CalcVarKind = 0,
                CustomHandlerId = (ushort)HotCustomCardId.StrikeSilent,
                OrderedVarNames = ["Damage"],
                BaseVarValues = [6m],
                UpgradedVarValues = [9m],
                IsAllowedInBlitz = true,
                IsStrikeTag = true,
            },
            new()
            {
                DefId = 3,
                CanonicalDefId = 3,
                CardId = HotCustomCardId.SecretWeapon,
                CustomCardId = HotCustomCardId.SecretWeapon,
                Entry = "SECRET_WEAPON",
                Type = CardType.Skill,
                Target = TargetType.Self,
                BaseCost = 0,
                UpgradedCost = 0,
                BaseStarCost = -1,
                BaseKeywords = 0,
                BaseDamage = 0,
                UpgradedDamage = 0,
                BaseBlock = 0,
                UpgradedBlock = 0,
                BaseMagic = 0,
                UpgradedMagic = 0,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = 0,
                OpStart = 0,
                OpCount = 0,
                CalcVarKind = 0,
                CustomHandlerId = (ushort)HotCustomCardId.SecretWeapon,
                OrderedVarNames = [],
                BaseVarValues = [],
                UpgradedVarValues = [],
                IsAllowedInBlitz = true,
            },
        };

        var powers = new HotPowerDef[]
        {
            new()
            {
                DefId = 0,
                Entry = string.Empty,
                Type = PowerType.Buff,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                HasRelevantTurnStartAmount = false,
                HasRelevantSkipDurationTick = false,
                SetupWeight = 0,
                OrderedVarNames = [],
                DefaultVarValues = [],
            },
            new()
            {
                DefId = 1,
                PowerId = HotPowerId.SimpletonPower,
                Domain = HotPowerDomain.Fool,
                Entry = "SIMPLETON_POWER",
                Type = PowerType.Buff,
                HookMask = HotHookMask.AfterAutoPostPlay,
                CanHealPlayer = false,
                HasRelevantTurnStartAmount = false,
                HasRelevantSkipDurationTick = false,
                SetupWeight = 0,
                OrderedVarNames = [],
                DefaultVarValues = [],
            },
        };

        var monsterMoveNode = new HotMonsterNode
        {
            NodeId = 0,
            MoveId = "BITE_MOVE",
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = 4,
            Repeats = 1,
            Attacks = [new HotMonsterAttack(4, 1)],
            NextNode = 0,
            BranchTargets = [],
            BranchWeights = [],
            BranchRepeatTypes = [],
            BranchMaxTimes = [],
            BranchCooldowns = [],
            Cooldown = 0,
            MustPerformOnceBeforeRepeat = false,
            CannotRepeat = false,
            ConditionalKind = HotMonsterConditionalKind.None,
            MoveEffects = [],
        };

        var monsterMachine = new HotMonsterMachine
        {
            MonsterDefId = 1,
            MonsterEntry = "FUZZY_WURM_CRAWLER",
            InitialNode = 0,
            Nodes = [monsterMoveNode],
            NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["BITE_MOVE"] = 0 },
        };

        var monsters = new HotMonsterDef[]
        {
            new()
            {
                DefId = 0,
                Entry = string.Empty,
                TypeName = string.Empty,
                StateKind = HotMonsterStateKind.None,
                MachineIndex = -1,
            },
            new()
            {
                DefId = 1,
                MonsterId = HotMonsterId.FuzzyWurmCrawler,
                Entry = "FUZZY_WURM_CRAWLER",
                TypeName = "FuzzyWurmCrawler",
                StateKind = HotMonsterStateKind.None,
                MachineIndex = 0,
            },
        };

        var cardDefById = new ushort[Enum.GetValues<HotCustomCardId>().Max(static v => (int)v) + 1];
        cardDefById[(int)HotCustomCardId.Purity] = 1;
        cardDefById[(int)HotCustomCardId.StrikeSilent] = 2;
        cardDefById[(int)HotCustomCardId.SecretWeapon] = 3;

        var powerDefById = new ushort[Enum.GetValues<HotPowerId>().Max(static v => (int)v) + 1];
        powerDefById[(int)HotPowerId.SimpletonPower] = 1;

        var relicDefById = new ushort[Enum.GetValues<HotRelicId>().Max(static v => (int)v) + 1];
        var relicStateSlotById = new byte[relicDefById.Length];
        var hasActiveRelicById = new bool[relicDefById.Length];
        var potionDefById = new ushort[Enum.GetValues<HotCustomPotionId>().Max(static v => (int)v) + 1];
        var monsterDefById = new ushort[Enum.GetValues<HotMonsterId>().Max(static v => (int)v) + 1];
        monsterDefById[(int)HotMonsterId.FuzzyWurmCrawler] = 1;
        var orbDefById = new byte[Enum.GetValues<HotOrbId>().Max(static v => (int)v) + 1];
        var enchDefById = new byte[Enum.GetValues<HotEnchantmentId>().Max(static v => (int)v) + 1];
        var afflDefById = new byte[Enum.GetValues<HotAfflictionId>().Max(static v => (int)v) + 1];

        var relicHooksByBit = new byte[64][];
        Array.Fill(relicHooksByBit, Array.Empty<byte>());

        return new HotRules
        {
            Cards = cards,
            Powers = powers,
            Relics = [new HotRelicDef { DefId = 0, Entry = string.Empty, HookMask = HotHookMask.None, IsStateful = false, IsTracked = false, CanHealPlayer = false, CanGenerateUnknown = false }],
            Potions = [new HotPotionDef { DefId = 0, Entry = string.Empty, Target = TargetType.None, CanHealPlayer = false, CanGenerateUnknown = false }],
            Orbs = [new HotOrbDef { DefId = 0, Entry = string.Empty, BasePassiveVal = 0, BaseEvokeVal = 0 }],
            Enchantments = [new HotEnchantmentDef { DefId = 0, Entry = string.Empty, HasMomentumExtraDamage = false }],
            Afflictions = [new HotAfflictionDef { DefId = 0, Entry = string.Empty }],
            Monsters = monsters,
            EffectOps = [],
            MonsterMachines = [monsterMachine],
            CardDefIdByCardId = cardDefById,
            PowerDefIdByPowerId = powerDefById,
            RelicDefIdByRelicId = relicDefById,
            RelicStateSlotByRelicId = relicStateSlotById,
            HasActiveRelicByRelicId = hasActiveRelicById,
            PotionDefIdByPotionId = potionDefById,
            MonsterDefIdByMonsterId = monsterDefById,
            OrbDefIdByOrbId = orbDefById,
            EnchDefIdByEnchId = enchDefById,
            AfflDefIdByAfflId = afflDefById,
            ActiveRelicDefIds = [],
            ActiveRelics = [],
            StatefulRelicOrder = [],
            TrackedRelicOrder = [],
            RelicHooksByBit = relicHooksByBit,
            RelicDefIdToStateSlot = new Dictionary<ushort, byte>(),
            StaticRelicHookMask = 0,
            RulesSnapshot = new HotCombatRulesSnapshot(GameMode.Standard, 0, 0, null),
            MaxHandSize = 10,
            EncounterGoldForfeited = false,
            BaseMaxEnergy = 3,
            BaseHandDraw = 5,
            EnemySlotNames = ["slot_0"],
            EnemyMonsterEntries = ["FUZZY_WURM_CRAWLER"],
            RootPets = [],
            RootAllyOwnerSlots = [],
            CoverageManifest = new HotCoverageManifest
            {
                SupportedCardDefs = [true, true, true, true],
                SupportedPowerDefs = [true, true],
                SupportedRelicDefs = [true],
                SupportedMonsterDefs = [true, true],
                IsRootFullySupported = true,
                UnsupportedReasons = [],
            },
            CardDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal)
            {
                ["PURITY"] = 1,
                ["STRIKE_SILENT"] = 2,
                ["SECRET_WEAPON"] = 3,
            },
            PowerDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal)
            {
                ["SIMPLETON_POWER"] = 1,
            },
            RelicDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal),
            MonsterDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal)
            {
                ["FUZZY_WURM_CRAWLER"] = 1,
            },
        };
    }

    private static CombatHotState BuildPopulated30CardState(ushort uidOffset, bool dirtyPadding)
    {
        CombatHotState s = default;
        s.ActiveHookMask = 0x0000_0000_1234_5678UL;
        s.NextCreatureId = 17;
        s.RoundNumber = 3;
        s.PlayerTurnNumber = 3;
        s.ShuffleEventCount = 1;
        s.Energy = 3;
        s.Stars = 2;
        s.Gold = 147;
        s.DrawNextTurn = 1;
        s.LongTermResourceValue = 5;
        s.AngerCopiesGenerated = 2;
        s.BrightestFlameMaxHpSpent = 4;
        s.ShowOffRewards = 1;

        s.Player = new HotCreature
        {
            CombatId = 1,
            CurrentHp = 71,
            MaxHp = 80,
            Block = 12,
            Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster | HotCreatureFlags.IsPlayer,
            SlotIdx = 0,
            Pad = dirtyPadding ? (ushort)0xAAAA : (ushort)0,
        };
        s.Osty = new HotCreature
        {
            CombatId = 2,
            CurrentHp = 15,
            MaxHp = 20,
            Block = 3,
            Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster | HotCreatureFlags.IsOsty | HotCreatureFlags.IsPet,
            SlotIdx = 1,
            Pad = dirtyPadding ? (ushort)0xBBBB : (ushort)0,
        };
        if (dirtyPadding)
        {
            s.Wuppy.CombatId = 999;
            s.Wuppy.CurrentHp = 77;
            s.Wuppy.Pad = 0xCCCC;
        }

        s.CombatFlags = HotCombatFlags.IsInProgress
            | HotCombatFlags.PlayerHooksActive
            | HotCombatFlags.HasOsty
            | HotCombatFlags.HasHistoryCourseCard;

        s.HistoryFinishedPlays = 4;
        s.HistoryEtherealPlays = 1;
        s.HistoryLightningChannels = 2;
        s.HistoryUnblockedHitsReceived = 1;
        s.HistoryCardsDrawn = 14;
        s.HistoryCardsGenerated = 2;

        s.HandCount = 5;
        s.DrawCount = 12;
        s.DiscardCount = 8;
        s.ExhaustCount = 4;
        s.PlayCount = 1;
        s.NextCardUid = (ushort)(uidOffset + 100);

        for (int i = 0; i < 11; i++)
            s.Growth[i] = (ushort)(i + 1);
        if (dirtyPadding)
            s.Growth[11] = 0xBEEF;

        s.CurrentSide = HotCombatSide.Player;
        s.PlayerPhase = 1;
        s.TerminalOutcome = HotCombatOutcome.Ongoing;
        s.MaxHandSize = 10;
        s.EnemyCount = 2;
        s.RosterCount = 2;
        s.PowerCount = 4;
        s.RelicStateCount = 2;
        s.OrbCount = 2;
        s.OrbCapacity = 3;
        s.PotionSlotCount = 3;
        s.ArrowCount = 3;
        // Potions[0]=5 (occupied) & Potions[2]=9 (occupied) are combat-generated; Potions[1]=0 (empty) & slot 5 (unused).
        // When dirtyPadding=true, set stale bits 1 and 5 so Pack canonicalization must mask them off to 0b0000_0101.
        s.CombatGeneratedPotionMask = dirtyPadding ? (ushort)0b0010_0111 : (ushort)0b0000_0101;
        if (dirtyPadding)
        {
            s.PadCore1 = 0xAA;
            s.PadCore2 = 0xBB;
            s.PadCore3 = 0xCC;
        }

        for (int i = 0; i < 16; i++)
            s.Counters[i] = i * 3 + 1;

        for (int i = 0; i < HotLimits.MaxRngStreams; i++)
        {
            s.Rng[i] = HotRng.CreateFromSeed((ulong)(1000 + i));
            HotRng.Advance(ref s.Rng[i], i + 1);
            if (dirtyPadding)
                s.Rng[i].Pad = 0xDEADBEEF;
        }

        s.Potions[0] = 5;
        s.Potions[1] = 0;
        s.Potions[2] = 9;
        if (dirtyPadding)
            s.Potions[5] = 0x7777;

        s.Orbs[0] = new HotOrb { OrbTypeId = 1, Flags = 1, PassiveVal = 3, EvokeVal = 8 };
        s.Orbs[1] = new HotOrb { OrbTypeId = 2, Flags = 0, PassiveVal = 2, EvokeVal = 5 };
        if (dirtyPadding)
            s.Orbs[4] = new HotOrb { OrbTypeId = 9, Flags = 9, PassiveVal = 99, EvokeVal = 999 };

        s.Fool.Arrows[0] = 0x0021;
        s.Fool.Arrows[1] = 0x0002;
        // 0x0041 = Away on enemySlot 2; dirtyPadding sets retired bit 4 (0x0010) to verify ZeroExplicitPadding masks it off.
        s.Fool.Arrows[2] = dirtyPadding ? (ushort)0x0051 : (ushort)0x0041;
        s.Fool.MelodyStarted[0] = 1;
        s.Fool.MelodyFinished[1] = 2;
        s.Fool.MelodyCardsFinished = 3;
        if (dirtyPadding)
        {
            s.Fool.Arrows[10] = 0xFFFF;
            s.Fool.Pad0 = 0xAA;
            s.Fool.Pad1 = 0xBBBB;
        }

        s.ActiveEnemyRoster[0] = 0;
        s.ActiveEnemyRoster[1] = 1;
        if (dirtyPadding)
            s.ActiveEnemyRoster[5] = 0x55;

        for (int e = 0; e < 2; e++)
        {
            ref HotEnemy enemy = ref s.Enemies[e];
            enemy.Vital = new HotCreature
            {
                CombatId = (uint)(10 + e),
                CurrentHp = 40 + e * 10,
                MaxHp = 50 + e * 10,
                Block = e * 5,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                SlotIdx = (byte)(3 + e),
                Pad = dirtyPadding ? (ushort)0xDDDD : (ushort)0,
            };
            enemy.MonsterDefId = (ushort)(1 + e);
            enemy.CurrentMoveNode = (short)(e + 1);
            enemy.DeathPhase = HotDeathPhase.None;
            enemy.Flags = HotEnemyFlags.Awake;
            enemy.RecentMoveCount = 2;
            enemy.RecentMoves[0] = 1;
            enemy.RecentMoves[1] = 2;
            if (dirtyPadding)
                enemy.RecentMoves[5] = 0xEE;
            enemy.EverUsedMovesMask = 0b110UL;
            enemy.AiRegs[0] = 7 + e;
        }

        ushort refUidPower = (ushort)(uidOffset + 3);
        ushort refUidMelody = (ushort)(uidOffset + 7);
        ushort refUidHistory = (ushort)(uidOffset + 12);
        s.Fool.FirstPlayCardUid[0] = refUidMelody;
        s.HistoryCourseUid = refUidHistory;

        for (int p = 0; p < 4; p++)
        {
            s.Powers[p] = new HotPower
            {
                PowerDefId = (ushort)(1 + p),
                OwnerSlot = (byte)(p == 0 ? 0 : 3),
                ApplierSlot = 0,
                TargetSlot = 0xFF,
                Flags = p == 1 ? HotPowerFlags.SkipNextDurationTick : HotPowerFlags.None,
                AuxCardUid = p == 0 ? refUidPower : (ushort)0,
                Amount = p + 2,
                AmountOnTurnStart = p + 1,
                Aux0 = p * 10,
                Aux1 = p * 20,
            };
        }

        s.RelicStates[0] = new HotRelicState { Current = 3, PreviousOrAux = 1 };
        s.RelicStates[1] = new HotRelicState { Current = 6, PreviousOrAux = 0 };

        for (int i = 0; i < 30; i++)
        {
            ref HotCard c = ref s.Cards[i];
            c.CardDefId = (ushort)(1 + (i % 6));
            c.CardUid = (ushort)(uidOffset + i);
            c.UpgradeLevel = (byte)(i % 2);
            c.BaseEnergyCost = (sbyte)(1 + (i % 3));
            c.BaseStarCost = (sbyte)(i == 4 ? 1 : -1);
            c.BaseReplayCount = (byte)(i % 2);
            c.LocalKeywordsMask = i == 2 ? HotCardKeywordMask.Exhaust : HotCardKeywordMask.None;
            c.Flags = HotCardFlags.HasDeckVersion;
            c.EnchId = (byte)(i == 1 ? 1 : 0);
            c.EnchAmt = (short)(i == 1 ? 2 : 0);
            c.Var0Delta = (short)(i % 3);
            c.Var1Delta = (short)(i % 2);
            c.CardPrivate = i * 5;
            if (i % 5 == 0)
            {
                c.CostModCount = 1;
                c.EnergyCostMods[0] = new HotEnergyCostMod
                {
                    Amount = -1,
                    PackedFlags = HotEnergyCostMod.PackFlags(false, LocalCostModifierExpiration.EndOfTurn, false),
                };
            }
            if (dirtyPadding)
            {
                c.EnergyCostMods[3] = new HotEnergyCostMod { Amount = 99, PackedFlags = 0x0F };
                c.TempStarCostPacked = 0x3F;
            }
        }

        s.HistoryCourseCard = s.Cards[12];
        if (dirtyPadding)
            s.HistoryCourseCard.EnergyCostMods[2] = new HotEnergyCostMod { Amount = 55, PackedFlags = 0x05 };

        return s;
    }

    private static HashSet<int> ComputePaddingAndUnusedOffsets(in CombatHotState s)
    {
        HashSet<int> pads = [];
        void AddRange(int start, int length)
        {
            for (int i = 0; i < length; i++)
                pads.Add(start + i);
        }

        AddRange(80 + 18, 2);
        if ((s.CombatFlags & HotCombatFlags.HasOsty) == 0) AddRange(100, 20); else AddRange(100 + 18, 2);
        if ((s.CombatFlags & HotCombatFlags.HasWuppy) == 0) AddRange(120, 20); else AddRange(120 + 18, 2);
        // Offset 182..183 is CombatGeneratedPotionMask (active non-padding field).
        AddRange(184 + 22, 2);
        AddRange(221, 3);
        for (int i = 0; i < HotLimits.MaxRngStreams; i++)
            AddRange(480 + i * 40 + 36, 4);
        for (int i = s.PotionSlotCount; i < HotLimits.MaxPotions; i++)
            AddRange(880 + i * 2, 2);
        for (int i = s.OrbCount; i < HotLimits.MaxOrbs; i++)
            AddRange(904 + i * 8, 8);
        for (int i = s.ArrowCount; i < HotLimits.MaxArrows; i++)
            AddRange(984 + i * 2, 2);
        AddRange(984 + 71, 1);
        AddRange(984 + 78, 2);
        for (int i = s.RosterCount; i < HotLimits.MaxEnemies; i++)
            AddRange(1064 + i, 1);
        if ((s.CombatFlags & HotCombatFlags.HasHistoryCourseCard) == 0)
            AddRange(1080, 48);
        else
        {
            int hcMods = Math.Min((int)s.HistoryCourseCard.CostModCount, HotLimits.MaxEnergyCostMods);
            AddRange(1080 + 16 + hcMods * 3, (HotLimits.MaxEnergyCostMods - hcMods) * 3);
        }

        int offset = CombatHotState.FixedCoreSize;
        for (int e = 0; e < s.EnemyCount; e++)
        {
            AddRange(offset + 18, 2);
            int rc = Math.Min((int)s.Enemies[e].RecentMoveCount, HotLimits.MaxMonsterRecentMoves);
            AddRange(offset + 40 + rc, HotLimits.MaxMonsterRecentMoves - rc);
            offset += 64;
        }
        offset += s.PowerCount * 24;
        offset += s.RelicStateCount * 8;
        int totalCards = s.TotalCardCount;
        for (int c = 0; c < totalCards; c++)
        {
            int mc = Math.Min((int)s.Cards[c].CostModCount, HotLimits.MaxEnergyCostMods);
            AddRange(offset + 16 + mc * 3, (HotLimits.MaxEnergyCostMods - mc) * 3);
            offset += 48;
        }
        return pads;
    }

    private static int FirstDiffByte(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return a.Length == b.Length ? -1 : n;
    }

    private static void VerifyHotRngParity()
    {
        ulong[] seeds = [0UL, 1UL, 42UL, 0xDEADBEEFCAFEBABEUL, 0x9E3779B97F4A7C15UL];
        foreach (ulong seed in seeds)
        {
            Rng native = new(seed);
            HotRngState hot = HotRng.CreateFromSeed(seed);
            AssertRngStateEq(native, in hot, $"seed={seed} init");

            for (int i = 0; i < 1000; i++)
            {
                switch (i % 6)
                {
                    case 0:
                        Check(native.NextUnsignedLong() == HotRng.NextULong(ref hot), $"NextULong mismatch at draw {i} seed {seed}");
                        break;
                    case 1:
                        Check(BitConverter.DoubleToInt64Bits(native.NextDouble()) == BitConverter.DoubleToInt64Bits(HotRng.NextDouble(ref hot)),
                            $"NextDouble mismatch at draw {i} seed {seed}");
                        break;
                    case 2:
                        Check(BitConverter.SingleToInt32Bits(native.NextFloat()) == BitConverter.SingleToInt32Bits(HotRng.NextFloat(ref hot)),
                            $"NextFloat mismatch at draw {i} seed {seed}");
                        break;
                    case 3:
                        int max = (i % 97) + 1;
                        Check(native.NextInt(max) == HotRng.NextInt(ref hot, max), $"NextInt({max}) mismatch at draw {i} seed {seed}");
                        break;
                    case 4:
                        int lo = -10 + (i % 15);
                        int hi = lo + 1 + (i % 30);
                        Check(native.NextInt(lo, hi) == HotRng.NextInt(ref hot, lo, hi), $"NextInt({lo},{hi}) mismatch at draw {i} seed {seed}");
                        break;
                    case 5:
                        Check(native.NextBool() == HotRng.NextBool(ref hot), $"NextBool mismatch at draw {i} seed {seed}");
                        break;
                }
            }
            AssertRngStateEq(native, in hot, $"seed={seed} after 1000 draws");

            int[] lengths = [0, 1, 2, 5, 13, 30, 50];
            foreach (int len in lengths)
            {
                List<int> nativeList = Enumerable.Range(0, len).ToList();
                int[] hotArr = Enumerable.Range(0, len).ToArray();
                nativeList.UnstableShuffle(native);
                HotRng.UnstableShuffle(hotArr.AsSpan(), ref hot);
                for (int k = 0; k < len; k++)
                    Check(nativeList[k] == hotArr[k], $"UnstableShuffle mismatch seed={seed} len={len} idx={k}");
                AssertRngStateEq(native, in hot, $"seed={seed} shuffle len={len}");
            }
        }
    }

    private static void AssertRngStateEq(Rng native, in HotRngState hot, string ctx)
    {
        var ser = native.ToSerializable();
        Check(ser.counter == hot.Counter
            && ser.state0 == hot.S0
            && ser.state1 == hot.S1
            && ser.state2 == hot.S2
            && ser.state3 == hot.S3,
            $"HotRng state diverged ({ctx}): native=({ser.counter},{ser.state0:X},{ser.state1:X},{ser.state2:X},{ser.state3:X}) " +
            $"hot=({hot.Counter},{hot.S0:X},{hot.S1:X},{hot.S2:X},{hot.S3:X})");
    }

    private static void VerifyHotPiles()
    {
        CombatHotState s = default;
        s.MaxHandSize = 10;
        s.Rng[(int)HotRngStream.Shuffle] = HotRng.CreateFromSeed(12345UL);

        for (ushort id = 1; id <= 2; id++)
            HotPiles.AddCard(ref s, new HotCard { CardDefId = id, CardUid = id }, HotPileKind.Hand, s.HandCount);
        for (ushort id = 3; id <= 5; id++)
            HotPiles.AddCard(ref s, new HotCard { CardDefId = id, CardUid = id }, HotPileKind.Draw, s.DrawCount);
        for (ushort id = 6; id <= 7; id++)
            HotPiles.AddCard(ref s, new HotCard { CardDefId = id, CardUid = id }, HotPileKind.Discard, s.DiscardCount);
        HotPiles.AddCard(ref s, new HotCard { CardDefId = 8, CardUid = 8 }, HotPileKind.Exhaust, 0);

        Check(HotPiles.DrawTopToHand(ref s), "DrawTopToHand returned false.");
        Check(s.HandCount == 3 && s.DrawCount == 2 && s.Cards[2].CardDefId == 3 && s.Cards[3].CardDefId == 4,
            "DrawTopToHand zone boundary mismatch.");

        int playIdx = HotPiles.MoveCard(ref s, 1, HotPileKind.Play, 0);
        Check(s.HandCount == 2 && s.PlayCount == 1 && s.Cards[playIdx].CardDefId == 2,
            "MoveCard Hand->Play mismatch.");
        Check(s.Cards[0].CardDefId == 1 && s.Cards[1].CardDefId == 3,
            "Hand order corrupted after MoveCard.");

        int discIdx = HotPiles.MoveCard(ref s, playIdx, HotPileKind.Discard, s.DiscardCount);
        Check(s.PlayCount == 0 && s.DiscardCount == 3 && s.Cards[discIdx].CardDefId == 2,
            "MoveCard Play->Discard mismatch.");
        int dStart = HotPiles.ZoneStart(in s, HotPileKind.Discard);
        Check(s.Cards[dStart].CardDefId == 6 && s.Cards[dStart + 1].CardDefId == 7 && s.Cards[dStart + 2].CardDefId == 2,
            "Discard order corrupted.");

        HotPiles.RemoveCard(ref s, HotPiles.ZoneStart(in s, HotPileKind.Exhaust));
        Check(s.ExhaustCount == 0 && s.TotalCardCount == 7, "RemoveCard mismatch.");

        HotExecScratch scratch = new();
        CombatHotState warm = s;
        HotPiles.ShuffleDiscardIntoDraw(ref warm, null, scratch);

        Rng nativeRng = new(12345UL);
        List<ushort> expectedOrder = [2, 4, 5, 6, 7];
        expectedOrder.UnstableShuffle(nativeRng);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        HotPiles.ShuffleDiscardIntoDraw(ref s, null, scratch);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Check(allocAfter - allocBefore == 0, $"ShuffleDiscardIntoDraw allocated {allocAfter - allocBefore} bytes (expected 0).");
        Check(s.DrawCount == 5 && s.DiscardCount == 0 && s.ShuffleEventCount == 1,
            "ShuffleDiscardIntoDraw counts mismatch.");
        for (int i = 0; i < 5; i++)
            Check(s.Cards[s.DrawStart + i].CardDefId == expectedOrder[i],
                $"ShuffleDiscardIntoDraw order mismatch at {i}: got {s.Cards[s.DrawStart + i].CardDefId}, expected {expectedOrder[i]}.");
        AssertRngStateEq(nativeRng, in s.Rng[(int)HotRngStream.Shuffle], "ShuffleDiscardIntoDraw RNG");
    }

    private static void VerifyHotCostModifiers()
    {
        HotCard card = new() { CardDefId = 1, CardUid = 10, BaseEnergyCost = 2, BaseStarCost = -1 };
        HotColdSidecar? cold = null;

        HotCostModifiers.AddEnergyModifier(ref card, ref cold, -1, false, (int)LocalCostModifierExpiration.EndOfTurn, false);
        HotCostModifiers.AddEnergyModifier(ref card, ref cold, -1, false, (int)LocalCostModifierExpiration.EndOfTurn, false);
        Check(card.CostModCount == 2 && HotCostModifiers.GetLocalEnergyCost(in card, cold) == 0 && cold == null,
            "Consecutive relative cost modifiers should stay verbatim inline.");

        HotCostModifiers.AddEnergyModifierExact(ref card, ref cold, 1, false, (int)LocalCostModifierExpiration.WhenPlayed, false);
        HotCostModifiers.AddEnergyModifierExact(ref card, ref cold, 1, false, (int)LocalCostModifierExpiration.EndOfCombat, false);
        HotCostModifiers.AddEnergyModifierExact(ref card, ref cold, 1, false, (int)LocalCostModifierExpiration.EndOfTurn, false);
        HotCostModifiers.AddEnergyModifierExact(ref card, ref cold, 1, false, (int)LocalCostModifierExpiration.WhenPlayed, false);
        Check((card.Flags & HotCardFlags.HasCostOverflow) != 0 && cold?.CostOverflow?.Length == 1,
            "Cost modifier overflow transition failed.");
        Check(HotCostModifiers.GetLocalEnergyCost(in card, cold) == 4,
            $"Unexpected overflow local energy cost: {HotCostModifiers.GetLocalEnergyCost(in card, cold)}.");

        HotCostModifiers.ExpireAfterPlay(ref card, ref cold);
        Check((card.Flags & HotCardFlags.HasCostOverflow) == 0 && card.CostModCount == 4 && cold == null,
            "Overflow demotion after ExpireAfterPlay failed.");
        Check(HotCostModifiers.GetLocalEnergyCost(in card, cold) == 2,
            $"Unexpected cost after ExpireAfterPlay: {HotCostModifiers.GetLocalEnergyCost(in card, cold)}.");
    }

    public static int RunParityChecks(string[] args)
    {
        bool runA = true, runB1 = true, runB2 = true, runC = true;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--gate" && i + 1 < args.Length)
            {
                string gate = args[++i].ToLowerInvariant();
                runA = gate.Contains('a');
                bool hasB1 = gate.Contains("b1");
                bool hasB2 = gate.Contains("b2");
                if (hasB1 || hasB2)
                {
                    runB1 = hasB1;
                    runB2 = hasB2;
                }
                else
                {
                    runB1 = gate.Contains('b');
                    runB2 = gate.Contains('b');
                }
                runC = gate.Contains('c');
            }
        }

        string repoRoot = ResolveRepoRoot();
        string outDir = Path.Combine(repoRoot, ".local", "offline-harness", "hot-parity");
        Directory.CreateDirectory(outDir);

        HarnessLog.TraceInit = false;
        HarnessLog.VerboseGameLog = false;
        HarnessLog.Language = "eng";

        MainLoopContext loop = new();
        SynchronizationContext.SetSynchronizationContext(loop);

        GameBootstrap.ApplyGodotBypasses();
        _ = GameBootstrap.SkipGodotNodeStaticConstructors();
        _ = GameBootstrap.InitializeStaticState();
        HarnessOptions bootOptions = new()
        {
            WorkspaceDirectory = Path.GetDirectoryName(outDir)!,
            OutputDirectory = outDir,
            Profile = "Custom",
        };
        _ = ModRuntime.Initialize(bootOptions);

        int failures = 0;
        try
        {
            if (runA)
            {
                Console.WriteLine();
                Console.WriteLine("=== Gate A: Root Capture Parity (19 Vanilla Roots + Pack/Unpack Round-Trip) ===");
                failures += RunGateA(repoRoot, outDir, loop);
            }

            if (runB1)
            {
                Console.WriteLine();
                Console.WriteLine("=== Gate B1: HotKernel Multi-Turn Self-Consistency (All 6 Characters incl. Fool) ===");
                failures += RunGateB1SelfConsistency(loop);
            }

            if (runB2)
            {
                Console.WriteLine();
                Console.WriteLine("=== Gate B2: HotSearch DOP=1 vs DOP=8 Determinism (dev-00 & dev-01) ===");
                failures += RunGateB2Determinism(repoRoot, outDir, loop);
            }

            if (runC)
            {
                Console.WriteLine();
                Console.WriteLine("=== Gate C: HotKernel Micro-Benchmark (50,000 Unpack+PlayCard+Pack+Hash) ===");
                failures += RunGateC(loop);
            }
        }
        finally
        {
            CleanupActiveRun();
            ModRuntime.Session?.Dispose();
            ModRuntime.FlushDiagnostics();
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "ALL --verify-hot-parity GATES PASSED (0 failures)"
            : $"--verify-hot-parity FAILED ({failures} failures)");
        return failures == 0 ? 0 : 1;
    }

    private static int RunGateA(string repoRoot, string outDir, MainLoopContext loop)
    {
        List<(string Label, UnattendedTestRequest Request)> roots = [];

        string noveltyDir = Path.Combine(repoRoot, "coverage", "corpora", "novelty");
        foreach (string path in Directory.GetFiles(noveltyDir, "dev-*.json")
            .Concat(Directory.GetFiles(noveltyDir, "holdout-*.json"))
            .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
        {
            string label = Path.GetFileNameWithoutExtension(path);
            UnattendedTestRequest req = JsonSerializer.Deserialize<UnattendedTestRequest>(
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    scenarioId = label,
                    cards = Array.Empty<object>(),
                    generatedScenarioPath = path,
                }),
                UnattendedTestFiles.JsonOptions)!;
            roots.Add((label, req));
        }

        string strategyDir = Path.Combine(repoRoot, "coverage", "corpora", "strategy", "roots");
        foreach (string name in new[] { "GA-IRONCLAD-ELITE-00-request.json", "GA-SILENT-BOSS-00-request.json" })
        {
            string reqPath = Path.Combine(strategyDir, name);
            UnattendedTestRequest req = GeneratedScenarioSetup.ReadRequest(reqPath);
            if (req.GeneratedScenarioPath != null && !Path.IsPathRooted(req.GeneratedScenarioPath))
            {
                string absSpec = Path.GetFullPath(Path.Combine(repoRoot, req.GeneratedScenarioPath));
                var json = JsonSerializer.SerializeToNode(req, UnattendedTestFiles.JsonOptions)!.AsObject();
                json["generatedScenarioPath"] = absSpec;
                req = json.Deserialize<UnattendedTestRequest>(UnattendedTestFiles.JsonOptions)!;
            }
            roots.Add((req.ScenarioId, req));
        }

        Check(roots.Count == 19, $"Expected 19 vanilla roots, found {roots.Count}.");

        int passed = 0;
        int failed = 0;
        using PackedStateArena arena = new();

        foreach ((string label, UnattendedTestRequest request) in roots)
        {
            CleanupActiveRun();
            IDisposable? choiceScope = null;
            try
            {
                string evidenceDir = Path.Combine(outDir, "gate-a-evidence", label);
                Directory.CreateDirectory(evidenceDir);
                GeneratedScenarioSetup setup = GeneratedScenarioSetup.Prepare(request, evidenceDir);
                Task<IDisposable?> enter = setup.EnterCombatRoomAsync();
                loop.RunUntilCompleted(enter, TimeSpan.FromSeconds(120), $"GateA Enter {label}");
                choiceScope = enter.GetAwaiter().GetResult();

                CombatState combat = OfflineCombat.WaitForPlayableCombat(loop);
                setup.CaptureOpening(combat);
                if (!setup.Request.PreserveNativeCombatStateForTest)
                {
                    loop.RunUntilCompleted(
                        setup.Session.InjectInitialStateAsync(combat, LocalContext.GetMe(combat)!),
                        TimeSpan.FromSeconds(30), $"GateA Inject {label}");
                }

                string liveRaw = ContinuationStamp.CaptureLive(combat).StateText;
                string liveStripped = HotContinuationStamp.StripModStampSections(liveRaw);

                HotRootBundle bundle = HotRootBuilder.BuildFromLive(combat);
                CombatHotState rootState = bundle.RootState;
                string hotText = HotContinuationStamp.CaptureFromHot(in rootState, bundle.RootCold, bundle.Rules);

                if (string.Equals(liveStripped, hotText, StringComparison.Ordinal))
                {
                    CombatHotState rtState = bundle.RootState;
                    HotColdSidecar? rtCold = bundle.RootCold;
                    arena.Reset();
                    int size = HotStatePacker.ComputePackedSize(in rtState);
                    Span<byte> buf = arena.Reserve(size);
                    int written = HotStatePacker.Pack(ref rtState, ref rtCold, buf, canonicalize: true);
                    HotStateHandle handle = arena.CommitReserved(written);
                    CombatHotState unpacked = default;
                    HotStatePacker.Unpack(arena.GetSpan(handle), ref unpacked);
                    string rtText = HotContinuationStamp.CaptureFromHot(in unpacked, rtCold, bundle.Rules);

                    if (!string.Equals(liveStripped, rtText, StringComparison.Ordinal))
                    {
                        var diffs = new ContinuationStamp(liveStripped).DescribeDifferences(new ContinuationStamp(rtText), 5);
                        Console.WriteLine($"[FAIL] Gate A {label} (Pack/Unpack round-trip diff): {string.Join(" | ", diffs)}");
                        failed++;
                    }
                    else
                    {
                        Console.WriteLine(
                            $"[PASS] Gate A {label}: 0-diff (packed={written} B, cards={bundle.RootState.TotalCardCount}, " +
                            $"enemies={bundle.RootState.EnemyCount}, powers={bundle.RootState.PowerCount}, cold={(bundle.RootCold == null ? "null" : "set")})");
                        passed++;
                    }
                }
                else
                {
                    var diffs = new ContinuationStamp(liveStripped).DescribeDifferences(new ContinuationStamp(hotText), 5);
                    Console.WriteLine($"[FAIL] Gate A {label}: {diffs.Count} diff(s):");
                    foreach (string d in diffs)
                        Console.WriteLine($"       -> {d}");
                    failed++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] Gate A {label}: {ex.GetType().Name}: {ex.Message}");
                failed++;
            }
            finally
            {
                choiceScope?.Dispose();
                CleanupActiveRun();
            }
        }

        Console.WriteLine($"Gate A Summary: {passed}/{roots.Count} PASS, {failed} FAIL");
        return failed;
    }

    private static int RunGateB1SelfConsistency(MainLoopContext loop)
    {
        HarnessScenario[] scenarios =
        [
            new("IRONCLAD", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS1", 0, 0),
            new("SILENT", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS4", 0, 0),
            new("DEFECT", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS5", 0, 0),
            new("REGENT", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS6", 0, 0),
            new("NECROBINDER", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS7", 0, 0),
            new("FOOL", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS8", 0, 0),
        ];

        int totalSteps = 0;
        int totalFailures = 0;
        byte[] packA = new byte[HotLimits.MaxPackedStateBytes];
        byte[] packB = new byte[HotLimits.MaxPackedStateBytes];

        foreach (HarnessScenario scenario in scenarios)
        {
            CleanupActiveRun();
            try
            {
                Task enter = OfflineCombat.EnterCombatRoomAsync(scenario);
                loop.RunUntilCompleted(enter, TimeSpan.FromSeconds(120), $"GateB1 Enter {scenario.CharacterId}");
                CombatState combat = OfflineCombat.WaitForPlayableCombat(loop);

                HotRootBundle bundle = HotRootBuilder.BuildFromLive(combat);
                HotExecScratch scratch = new();
                HotAction[] legalBuf = new HotAction[64];
                HotChoiceSelection[] choiceOptBuf = new HotChoiceSelection[32];

                int scenarioSteps = 0;
                int scenarioFailures = 0;
                for (int episode = 0; episode < 2; episode++)
                {
                    CombatHotState state = bundle.RootState;
                    HotColdSidecar? cold = bundle.RootCold;
                    System.Random picker = new(3000 + episode * 97 + scenario.CharacterId.Length * 17);
                    List<(HotAction Action, HotChoiceSelection[] Choices)> replayLog = [];

                    for (int step = 1; step <= 25; step++)
                    {
                        if (state.TerminalOutcome != HotCombatOutcome.Ongoing)
                            break;

                        HotParallelExpander.AssignDeterministicCardUids(ref state);
                        int legalCount = HotCombatEngine.EnumerateLegalActions(in state, cold, bundle.Rules, legalBuf);
                        if (legalCount == 0)
                            break;

                        HotAction chosen = episode == 0 ? legalBuf[0] : legalBuf[picker.Next(legalCount)];
                        List<HotChoiceSelection> choices = [];
                        HotStepResult res;
                        while (true)
                        {
                            CombatHotState probe = state;
                            HotColdSidecar? probeCold = cold;
                            res = HotCombatEngine.Step(ref probe, ref probeCold, bundle.Rules, scratch, chosen,
                                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(choices));
                            if (!res.NeedsChoice)
                            {
                                state = probe;
                                cold = probeCold;
                                break;
                            }
                            if (choices.Count >= HotLimits.MaxChoicesPerAction)
                            {
                                chosen = HotAction.EndTurn();
                                choices.Clear();
                                continue;
                            }
                            int optCount = HotCombatEngine.EnumerateChoiceOptions(in probe, probeCold, bundle.Rules, scratch, choiceOptBuf);
                            if (optCount == 0)
                            {
                                if (scratch.PendingChoiceMin == 0)
                                    choices.Add(new HotChoiceSelection(HotChoiceKind.None, 0, 0));
                                else
                                {
                                    chosen = HotAction.EndTurn();
                                    choices.Clear();
                                }
                            }
                            else
                            {
                                choices.Add(choiceOptBuf[0]);
                            }
                        }

                        Check(res.Executed, $"HotCombatEngine.Step returned Executed=false on {scenario.CharacterId} step {step}.");
                        replayLog.Add((chosen, choices.ToArray()));

                        // Verify Pack -> Unpack -> Pack byte-identity and hash stability at every step
                        CombatHotState copy1 = state;
                        HotColdSidecar? cold1 = cold;
                        int len1 = HotStatePacker.Pack(ref copy1, ref cold1, packA, canonicalize: true);
                        HotHash128 hash1 = HotHash.ComputeHash(packA.AsSpan(0, len1), cold1);

                        CombatHotState unpacked = default;
                        HotStatePacker.Unpack(packA.AsSpan(0, len1), ref unpacked);
                        HotColdSidecar? cold2 = cold1;
                        int len2 = HotStatePacker.Pack(ref unpacked, ref cold2, packB, canonicalize: true);
                        HotHash128 hash2 = HotHash.ComputeHash(packB.AsSpan(0, len2), cold2);

                        if (len1 != len2 || !packA.AsSpan(0, len1).SequenceEqual(packB.AsSpan(0, len2)) || hash1 != hash2)
                        {
                            Console.WriteLine($"[FAIL] Gate B1 {scenario.CharacterId} ep={episode} step={step}: Pack/Unpack round-trip diverged.");
                            scenarioFailures++;
                            totalFailures++;
                            break;
                        }

                        scenarioSteps++;
                        totalSteps++;
                    }

                    // Deterministic full replay from root must land on the exact same packed bytes + hash
                    CombatHotState replay = bundle.RootState;
                    HotColdSidecar? replayCold = bundle.RootCold;
                    foreach ((HotAction act, HotChoiceSelection[] ch) in replayLog)
                    {
                        HotParallelExpander.AssignDeterministicCardUids(ref replay);
                        HotStepResult r = HotCombatEngine.Step(ref replay, ref replayCold, bundle.Rules, scratch, act, ch);
                        Check(r.Executed && !r.NeedsChoice, $"Deterministic replay failed on {scenario.CharacterId}.");
                    }
                    CombatHotState origCopy = state;
                    HotColdSidecar? origCold = cold;
                    int origLen = HotStatePacker.Pack(ref origCopy, ref origCold, packA, canonicalize: true);
                    int repLen = HotStatePacker.Pack(ref replay, ref replayCold, packB, canonicalize: true);
                    if (origLen != repLen || !packA.AsSpan(0, origLen).SequenceEqual(packB.AsSpan(0, repLen)))
                    {
                        Console.WriteLine($"[FAIL] Gate B1 {scenario.CharacterId} ep={episode}: deterministic replay diverged from live walk.");
                        scenarioFailures++;
                        totalFailures++;
                    }
                }

                Console.WriteLine(
                    $"[{(scenarioFailures == 0 ? "PASS" : "FAIL")}] Gate B1 {scenario.CharacterId}: " +
                    $"{scenarioSteps} steps across 2 episodes (Pack/Unpack + replay 0-diff)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] Gate B1 {scenario.CharacterId}: {ex.GetType().Name}: {ex.Message}");
                totalFailures++;
            }
            finally
            {
                CleanupActiveRun();
            }
        }

        Check(totalSteps >= 60, $"Gate B1 executed only {totalSteps} steps (expected >= 60).");
        Console.WriteLine($"Gate B1 Summary: {totalSteps} steps across 6 characters, {totalFailures} failure(s)");
        return totalFailures;
    }

    private static int RunGateB2Determinism(string repoRoot, string outDir, MainLoopContext loop)
    {
        string noveltyDir = Path.Combine(repoRoot, "coverage", "corpora", "novelty");
        string[] labels = ["dev-00-ironclad-elite", "dev-01-silent-elite"];
        int failures = 0;

        foreach (string label in labels)
        {
            CleanupActiveRun();
            IDisposable? choiceScope = null;
            try
            {
                string specPath = Path.Combine(noveltyDir, label + ".json");
                UnattendedTestRequest req = JsonSerializer.Deserialize<UnattendedTestRequest>(
                    JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        scenarioId = label,
                        cards = Array.Empty<object>(),
                        generatedScenarioPath = specPath,
                    }),
                    UnattendedTestFiles.JsonOptions)!;

                string evidenceDir = Path.Combine(outDir, "gate-b2-evidence", label);
                Directory.CreateDirectory(evidenceDir);
                GeneratedScenarioSetup setup = GeneratedScenarioSetup.Prepare(req, evidenceDir);
                Task<IDisposable?> enter = setup.EnterCombatRoomAsync();
                loop.RunUntilCompleted(enter, TimeSpan.FromSeconds(120), $"GateB2 Enter {label}");
                choiceScope = enter.GetAwaiter().GetResult();

                CombatState combat = OfflineCombat.WaitForPlayableCombat(loop);
                setup.CaptureOpening(combat);
                if (!setup.Request.PreserveNativeCombatStateForTest)
                {
                    loop.RunUntilCompleted(
                        setup.Session.InjectInitialStateAsync(combat, LocalContext.GetMe(combat)!),
                        TimeSpan.FromSeconds(30), $"GateB2 Inject {label}");
                }

                CombatRootSnapshot root = CombatRootSnapshot.Capture(combat);
                SolverDisplayNames names = SolverDisplayNames.Capture(combat);
                BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
                SolverSettingsSnapshot settings = SolverSettings.Capture();
                SearchPolicySnapshot basePolicy = SolverController.CaptureSearchPolicy(
                    settings, combat, includeTurnSetup: false, theftPolicy: SolverController.ResolveTheftPolicy(combat)) with
                {
                    Profile = new SolverSearchProfile(60, 30_000, 32, 18, 24, 60_000),
                    FixedBudget = true,
                    BudgetOverrideMilliseconds = 60_000,
                };

                foreach (bool coordinator in new[] { false, true })
                {
                    string mode = coordinator ? "Coordinator" : "Evaluate";
                    SearchPolicySnapshot p1 = basePolicy with { MaxDegreeOfParallelism = 1 };
                    SearchPolicySnapshot p8 = basePolicy with { MaxDegreeOfParallelism = 8 };
                    SolverResult r1 = coordinator
                        ? HotSearchCoordinator.Solve(root, names, damage, p1, CancellationToken.None, null)
                        : HotSearchCoordinator.SolveSingleBeam(root, names, damage, p1, CancellationToken.None);
                    SolverResult r8 = coordinator
                        ? HotSearchCoordinator.Solve(root, names, damage, p8, CancellationToken.None, null)
                        : HotSearchCoordinator.SolveSingleBeam(root, names, damage, p8, CancellationToken.None);

                    string sig1 = RouteSignature(r1);
                    string sig8 = RouteSignature(r8);
                    bool exact = string.Equals(sig1, sig8, StringComparison.Ordinal)
                        && r1.ProjectedBattleHpLost == r8.ProjectedBattleHpLost
                        && r1.PotionCount == r8.PotionCount
                        && r1.BestNode.Score == r8.BestNode.Score;
                    if (!exact)
                    {
                        Console.WriteLine(
                            $"[FAIL] Gate B2 {label} ({mode}): DOP=1 vs DOP=8 diverged: " +
                            $"dop1=(hp={r1.ProjectedBattleHpLost},pot={r1.PotionCount},score={r1.BestNode.Score},acts={r1.BestNode.Actions.Count}) " +
                            $"dop8=(hp={r8.ProjectedBattleHpLost},pot={r8.PotionCount},score={r8.BestNode.Score},acts={r8.BestNode.Actions.Count})");
                        failures++;
                    }
                    else
                    {
                        Console.WriteLine(
                            $"[PASS] Gate B2 {label} ({mode}): DOP=1 == DOP=8 exact " +
                            $"(hpLost={r1.ProjectedBattleHpLost}, pot={r1.PotionCount}, actions={r1.BestNode.Actions.Count}, score={r1.BestNode.Score:F0})");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] Gate B2 {label}: {ex.GetType().Name}: {ex.Message}");
                failures++;
            }
            finally
            {
                choiceScope?.Dispose();
                CleanupActiveRun();
            }
        }

        Console.WriteLine($"Gate B2 Summary: {failures} failure(s)");
        return failures;
    }

    private static string RouteSignature(SolverResult r)
        => string.Join(";", r.BestNode.Actions.Select(a =>
            $"{a.Turn}:{a.Kind}:{a.CardId}:{a.PotionId}:{a.TargetCombatId}:{a.CardOccurrence}:{a.Choice?.Cards.Count ?? 0}"));

    private static int RunGateC(MainLoopContext loop)
    {
        CleanupActiveRun();
        try
        {
            HarnessScenario scenario = new("IRONCLAD", "FUZZY_WURM_CRAWLER_WEAK", "OFFLINEHARNESS1", 0, 0);
            Task enter = OfflineCombat.EnterCombatRoomAsync(scenario);
            loop.RunUntilCompleted(enter, TimeSpan.FromSeconds(120), "GateC Enter");
            CombatState combat = OfflineCombat.WaitForPlayableCombat(loop);

            HotRootBundle bundle = HotRootBuilder.BuildFromLive(combat);
            CombatHotState rootState = bundle.RootState;
            HotAction[] legalBuf = new HotAction[32];
            int legalCount = HotCombatEngine.EnumerateLegalActions(in rootState, bundle.RootCold, bundle.Rules, legalBuf);
            HotAction hotAction = default;
            bool foundCard = false;
            for (int i = 0; i < legalCount; i++)
            {
                if (legalBuf[i].Kind == HotActionKind.PlayCard)
                {
                    hotAction = legalBuf[i];
                    foundCard = true;
                    break;
                }
            }
            Check(foundCard, "Gate C could not find a playable card action on root.");

            using PackedStateArena arena = new();
            CombatHotState rootCopy = bundle.RootState;
            HotColdSidecar? rootCold = bundle.RootCold;
            int packedSize = HotStatePacker.ComputePackedSize(in rootCopy);
            Span<byte> initSpan = arena.Reserve(packedSize);
            int rootPackedLen = HotStatePacker.Pack(ref rootCopy, ref rootCold, initSpan, canonicalize: true);
            HotStateHandle rootHandle = arena.CommitReserved(rootPackedLen);

            HotExecScratch scratch = new();
            byte[] packBuf = new byte[HotLimits.MaxPackedStateBytes];
            CombatHotState workState = default;
            ulong hashSink = 0;

            for (int i = 0; i < 1000; i++)
            {
                HotStatePacker.Unpack(arena.GetSpan(rootHandle), ref workState);
                HotColdSidecar? wc = rootCold;
                _ = HotCombatEngine.Step(ref workState, ref wc, bundle.Rules, scratch, hotAction);
                int len = HotStatePacker.Pack(ref workState, ref wc, packBuf, canonicalize: true);
                hashSink ^= HotHash.ComputeHash(packBuf.AsSpan(0, len), wc).Lo;
            }

            const int hotIters = 50_000;
            long hotAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            Stopwatch hotSw = Stopwatch.StartNew();
            for (int i = 0; i < hotIters; i++)
            {
                HotStatePacker.Unpack(arena.GetSpan(rootHandle), ref workState);
                HotColdSidecar? wc = rootCold;
                _ = HotCombatEngine.Step(ref workState, ref wc, bundle.Rules, scratch, hotAction);
                int len = HotStatePacker.Pack(ref workState, ref wc, packBuf, canonicalize: true);
                hashSink ^= HotHash.ComputeHash(packBuf.AsSpan(0, len), wc).Lo;
            }
            hotSw.Stop();
            long hotAllocAfter = GC.GetAllocatedBytesForCurrentThread();

            double hotUs = hotSw.Elapsed.TotalMicroseconds / hotIters;
            double hotTps = hotIters / hotSw.Elapsed.TotalSeconds;
            double hotBytesPerStep = (double)(hotAllocAfter - hotAllocBefore) / hotIters;

            string cardEntry = bundle.Rules.Cards[rootState.Cards[hotAction.SlotOrHandIdx].CardDefId].Entry;
            Console.WriteLine($"Action benchmarked: {cardEntry} | sink={hashSink:X16}");
            Console.WriteLine($"HotKernel (`Unpack+PlayCard+Pack+Hash`): {hotIters} iters | {hotSw.Elapsed.TotalMilliseconds:F2} ms | {hotUs:F2} us/step | {hotTps:N0} trans/s | {hotBytesPerStep:F1} B/step");

            if (hotTps < 100_000.0)
            {
                Console.WriteLine($"[FAIL] Gate C throughput {hotTps:N0} trans/s is below 100,000 trans/s floor.");
                return 1;
            }
            if (hotBytesPerStep > 64.0)
            {
                Console.WriteLine($"[FAIL] Gate C HotKernel allocated {hotBytesPerStep:F1} B/step (expected ~0 B/step).");
                return 1;
            }

            Console.WriteLine("[PASS] Gate C micro-benchmark");
            return 0;
        }
        finally
        {
            CleanupActiveRun();
        }
    }

    private static void CleanupActiveRun()
    {
        if (RunManager.Instance.IsInProgress)
            RunManager.Instance.CleanUp(graceful: false);
        else if (CombatManager.Instance.IsInProgress)
            CombatManager.Instance.Reset(graceful: false);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

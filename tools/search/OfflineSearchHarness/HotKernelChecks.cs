using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CombatSolver;
using CombatSolver.Engine.Common;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class HotKernelChecks
{
    private static string ResolveRepoRoot()
    {
        static bool HasCorpora(string dir)
            => Directory.Exists(Path.Combine(dir, "coverage", "corpora", "novelty"));

        string fallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
        if (HasCorpora(fallback))
            return fallback;

        // Portable harness layout (e.g. Vast.ai slot: <slot>/portable/harness/ beside <slot>/repo_mirror/).
        for (DirectoryInfo? cur = new DirectoryInfo(AppContext.BaseDirectory); cur != null; cur = cur.Parent)
        {
            if (HasCorpora(cur.FullName))
                return cur.FullName;
            string siblingMirror = Path.Combine(cur.FullName, "repo_mirror");
            if (HasCorpora(siblingMirror))
                return siblingMirror;
        }

        for (DirectoryInfo? cur = new DirectoryInfo(Environment.CurrentDirectory); cur != null; cur = cur.Parent)
        {
            if (HasCorpora(cur.FullName))
                return cur.FullName;
        }

        return fallback;
    }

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
        int foolStructSize = Unsafe.SizeOf<HotFoolState>();
        Check(foolStructSize == 80,
            $"Expected sizeof(HotFoolState)=80, got {foolStructSize}.");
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
        Check(unpacked.Fool.MelodyResets == 1,
            $"HotFoolState.MelodyResets did not survive Pack/Unpack: expected 1, got {unpacked.Fool.MelodyResets}.");

        CombatHotState mutatedReset = unpacked;
        mutatedReset.Fool.MelodyResets = 2;
        HotColdSidecar? mutatedResetCold = cold2;
        byte[] mutatedResetPacked = new byte[expectedSize];
        int mutatedResetLen = HotStatePacker.Pack(ref mutatedReset, ref mutatedResetCold, mutatedResetPacked, canonicalize: true);
        HotHash128 mutatedResetHash = HotHash.ComputeHash(mutatedResetPacked.AsSpan(0, mutatedResetLen), mutatedResetCold);
        Check(mutatedResetLen == packedLen1
            && !packed1.AsSpan().SequenceEqual(mutatedResetPacked.AsSpan(0, mutatedResetLen))
            && mutatedResetHash != hash1
            && !HotHash.PackedEquals(packed1, cold, mutatedResetPacked.AsSpan(0, mutatedResetLen), mutatedResetCold),
            "HotFoolState.MelodyResets mutation was NOT detected by Pack/HotHash/PackedEquals.");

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

        VerifySearchRetention();
        Console.WriteLine("[PASS] 8. Packed relocation (dynamic index + empty-handle guard), TT dominance, and WidenAfter prefix monotonicity");

        VerifySuffixLnsContracts();
        Console.WriteLine("[PASS] 9. Wave 4D Suffix LNS trace concat & first-turn signature determinism");

        VerifyLiveProgressInteractionState();
        Console.WriteLine("[PASS] 10. SearchInteractionState & SearchProgressDisplayState live preview/takeover state machine");

        VerifyAllForOneFullHandDiscardOrder();
        VerifyBlightStrikeTotalDamageAndNesting();
        Console.WriteLine("[PASS] 11. AllForOne full-hand discard tail ordering (0 B alloc) & BlightStrike nested/block/buffer/multi-hit TotalDamage");

        VerifyLowerBoundAndEarlyStopArchitecture();
        Console.WriteLine("[PASS] 12. L0-L3 lower-bound & early-stop architecture (screenshot-like, L2 prefix proof, soundness redlines, death-save, LocalChoiceTt, Opt2/Opt3/Opt4, 0 B alloc)");

        VerifyMeltedWaxPaperRelics();
        VerifyHiddenDaggersDampenRemovalUpgradesShivs();
        VerifyIllusionRevivingEnemyRetiresPiercingWailWithoutRestoringStrength();
        Console.WriteLine("[PASS] 13. 1.0.8 P0 HotKernel regressions: melted PaperPhrog/PaperKrane, HiddenDaggers+Sly Dampen removal -> SHIV+1 (0 B alloc), IllusionPower 0-HP PiercingWail retirement without Strength restore (0 B alloc)");

        VerifySearchResultLogCompactionAndTruncation();
        Console.WriteLine("[PASS] 14. CombatBugReportExporter search_reused compaction & non-poisoning 8 MiB truncation");

        VerifyPolicyChangePreviewInvalidation();
        Console.WriteLine("[PASS] 15. Policy change immediately clears stale RenderedRouteAdoptionSeed, CurrentTurnPreview, SpeculativeRoutePreview & StoppedResult");

        VerifyPrePlayVictoryHardPotionBypassAndTailChoiceTruncation();
        Console.WriteLine("[PASS] 16. AutoPrePlay lethal bypasses hard potion constraint (while non-wins still throw) & lockstep tail-choice truncation filter");

        VerifyCurseStatusEvalAndChoiceIntent();
        Console.WriteLine("[PASS] 17. Curse/Status/Ethereal evaluator, choice intent, rollout selection & anti-hard-ban reachability (0 B alloc)");

        VerifyEnergyCarryoverRelics();
        Console.WriteLine("[PASS] 18. PaelsTears (2->4->4->5) & IceCream (0->0->9 Whirlwind) energy carryover planning, beam protection & CostsX rollout (0 B alloc)");

        VerifyTurnSetupStratifiedRetention();
        Console.WriteLine("[PASS] 19. Depth-0 TurnSetup stratified beam protection (skewed branch retention, post-horizon release, determinism, 0 B alloc)");

        VerifyV0115Semantics();
        Console.WriteLine("[PASS] 20. v0.115.0 HotKernel semantic regressions (MelodyResets, melody multi-trigger & LostLute nesting, HarmonicShield+Stretch, SteadyCadence, ViolentChord, Tune, UpgradeCard/Optimism, Yah, KiVerse, ShowOff, DislikeYou, Compost, Fear, SuckPower, BeforeDamageReceived recompute, TaintedPower, prevented-death cleanup, SculptingStrike+)");

        VerifyUnknownCardKeywordThrowsPredictionUnsupported();
        Console.WriteLine("[PASS] 21. Unknown CardKeyword throws PredictionUnsupportedException");

        VerifyCardPoolModFailure();
        Console.WriteLine("[PASS] 22. Foreign card pool content reports its source in the setup failure message");

        Console.WriteLine($"ALL --check-hot-layout CHECKS PASSED in {sw.ElapsedMilliseconds} ms");
        return 0;
    }

    private static void VerifyCardPoolModFailure()
    {
        VanillaRootGate.CheckModelType(typeof(MegaCrit.Sts2.Core.Models.Cards.Shiv), "card_pool");
        Type foreign = typeof(HotKernelChecks);
        try
        {
            VanillaRootGate.CheckModelType(foreign, "card_pool");
            throw new InvalidOperationException("Foreign card pool content passed the vanilla gate.");
        }
        catch (IncompatibleGameplayModException ex)
        {
            string source = foreign.Assembly.GetName().Name!;
            if (ex.ModId != source || ex.Scope != "card_pool" || ex.Subject != foreign.FullName)
                throw new InvalidOperationException("Card pool failure lost its source.", ex);
            foreach (string language in new[] { "zhs", "eng" })
            {
                OfflineLocalization.Install(language);
                string message = SolverController.FormatSearchSetupFailure(ex);
                string warning = language == "zhs" ? "内容性 Mod" : "content mod";
                if (!message.Contains(source, StringComparison.Ordinal) || !message.Contains(warning, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Missing mod warning: {message}");
            }
        }
    }

    private static void VerifyUnknownCardKeywordThrowsPredictionUnsupported()
    {
        // All vanilla CardKeyword values must map cleanly.
        if (HotKeywords.ToMask(CardKeyword.None) != HotCardKeywordMask.None
            || HotKeywords.ToMask(CardKeyword.Exhaust) != HotCardKeywordMask.Exhaust
            || HotKeywords.ToMask(CardKeyword.Ethereal) != HotCardKeywordMask.Ethereal
            || HotKeywords.ToMask(CardKeyword.Innate) != HotCardKeywordMask.Innate
            || HotKeywords.ToMask(CardKeyword.Unplayable) != HotCardKeywordMask.Unplayable
            || HotKeywords.ToMask(CardKeyword.Retain) != HotCardKeywordMask.Retain
            || HotKeywords.ToMask(CardKeyword.Sly) != HotCardKeywordMask.Sly
            || HotKeywords.ToMask(CardKeyword.Eternal) != HotCardKeywordMask.Eternal)
        {
            throw new InvalidOperationException("Vanilla CardKeyword mapping mismatch.");
        }

        // Modded/unknown CardKeyword values must throw PredictionUnsupportedException (NotSupportedException),
        // never ArgumentOutOfRangeException and never silently map to None.
        CardKeyword[] unknownKeywords = [(CardKeyword)999, (CardKeyword)(-1)];
        foreach (CardKeyword unknown in unknownKeywords)
        {
            try
            {
                _ = HotKeywords.ToMask(unknown);
                throw new InvalidOperationException($"HotKeywords.ToMask({(int)unknown}) did not throw.");
            }
            catch (PredictionUnsupportedException ex)
            {
                if (!ex.Message.Contains(((int)unknown).ToString(), StringComparison.Ordinal))
                    throw new InvalidOperationException($"Exception message missing keyword code {(int)unknown}: {ex.Message}");
            }

            try
            {
                _ = HotKeywords.FromEnumerable([CardKeyword.Exhaust, unknown]);
                throw new InvalidOperationException($"HotKeywords.FromEnumerable({(int)unknown}) did not throw.");
            }
            catch (PredictionUnsupportedException)
            {
            }

            try
            {
                _ = HotKeywords.Has(HotCardKeywordMask.Exhaust, unknown);
                throw new InvalidOperationException($"HotKeywords.Has({(int)unknown}) did not throw.");
            }
            catch (PredictionUnsupportedException)
            {
            }
        }
    }

    private static void VerifyLiveProgressInteractionState()
    {
        SearchInteractionState interaction = new();
        interaction.ResetForSearch();
        long t0 = interaction.ProgressDisplay.StartedAtTick;

        SolverProgress p1 = new(
            StartTurnNumber: 1,
            CurrentTurnNumber: 1,
            CompletedTurnLayers: 0,
            PlayDepth: 1,
            ExpandedNodes: 10,
            ReviewedWorldlines: 10,
            MaxNodes: 1000,
            FrontierNodes: 5,
            EndedNodes: 0,
            ElapsedMilliseconds: 10,
            Phase: "正在搜索路线",
            PhaseKind: SearchPhaseKind.BaselineNoPotion,
            PhaseFocusTurn: 0);
        interaction.PublishProgress(p1);
        Check(interaction.TryCreateDisplayProgress(t0 + 10, out SolverProgress d1),
            "First progress tick should display immediately without waiting 200ms.");
        Check(d1.PhaseKind == SearchPhaseKind.BaselineNoPotion, "First display progress should preserve PhaseKind.");

        // Ordinary heartbeat within 200ms stays throttled
        SolverProgress p2 = p1 with { ExpandedNodes = 20, ReviewedWorldlines = 20, ElapsedMilliseconds = 30 };
        interaction.PublishProgress(p2);
        Check(!interaction.TryCreateDisplayProgress(t0 + 30, out _),
            "Steady-state heartbeat within 200ms must remain throttled.");

        // First candidate arrival flushes immediately
        SolverSpeculativeRoutePreview ongoingPreview = new(
            CandidateVersion: 1,
            StartTurnNumber: 1,
            ProjectedBattlePotionCount: 0,
            ProjectedBattleHpLost: 4,
            CombatEnded: false,
            OnlyDeathRoutesFound: false,
            HasRisk: false,
            Turns: [])
        {
            Won = false,
            Survives = true,
        };
        SolverProgress p3 = p2 with { SpeculativeRoutePreview = ongoingPreview, ElapsedMilliseconds = 50 };
        interaction.PublishProgress(p3);
        Check(interaction.TryCreateDisplayProgress(t0 + 50, out SolverProgress d3)
            && d3.SpeculativeRoutePreview?.CandidateVersion == 1,
            "First speculative candidate should flush immediately.");

        // First victory arrival flushes immediately
        SolverSpeculativeRoutePreview wonPreview = ongoingPreview with
        {
            CandidateVersion = 2,
            CombatEnded = true,
            Won = true,
            CombatEndedTurn = 3,
        };
        SolverProgress p4 = p3 with { SpeculativeRoutePreview = wonPreview, ElapsedMilliseconds = 80 };
        interaction.PublishProgress(p4);
        Check(interaction.TryCreateDisplayProgress(t0 + 80, out SolverProgress d4)
            && d4.SpeculativeRoutePreview?.Won == true,
            "First winning speculative candidate should flush immediately.");

        // Takeover request & single-shot gating
        SolverRouteAdoptionSeed seed = new(
            candidateVersion: 2,
            actions: [],
            materialize: () => throw new InvalidOperationException("Lazy materialize should not run until invoked."));
        Check(interaction.CanAcceptTakeover && interaction.CurrentTakeoverRequest == null,
            "Interaction must initially accept takeover.");
        Check(interaction.RequestAdoptRoute(seed), "First RequestAdoptRoute must succeed.");
        Check(interaction.IsAdoptingRoute && interaction.CurrentTakeoverRequest?.Kind == SearchTakeoverKind.AdoptRoute,
            "Interaction must expose active AdoptRoute takeover request.");
        Check(!interaction.RequestAdoptRoute(seed), "Duplicate takeover request must be rejected.");
        SearchTakeoverRequest? completed = interaction.CompleteTakeover();
        Check(completed?.Kind == SearchTakeoverKind.AdoptRoute && !interaction.CanAcceptTakeover,
            "CompleteTakeover must return active request and close takeover window.");
    }

    private static void VerifySearchResultLogCompactionAndTruncation()
    {
        PlanAction[] actions = Enumerable.Range(0, 150)
            .Select(i => new PlanAction(
                Kind: i % 5 == 4 ? PlanActionKind.EndTurn : PlanActionKind.PlayCard,
                Turn: (i / 5) + 1,
                CardId: i % 5 == 4 ? string.Empty : $"STRIKE_{(i % 7) + 1}",
                CardOccurrence: i % 2,
                TargetIndex: i % 5 == 4 ? -1 : 0,
                CardTitle: i % 5 == 4 ? "End Turn" : $"Strike {(i % 7) + 1}"))
            .ToArray();

        SolverResult synthetic = CreateSyntheticSolverResult(actions, startTurn: 1, combatEndedTurn: 30);
        string planHash = CombatBugReportExporter.ComputePlanHash(synthetic.BestNode.Actions, synthetic.TurnSetupChoices);
        Check(planHash.Length == 16, $"Expected 16-char hex planHash, got '{planHash}'.");
        Check(planHash == CombatBugReportExporter.ComputePlanHash(actions, []),
            "ComputePlanHash must be deterministic for identical action lists.");

        object fullRecord = CombatBugReportExporter.BuildFullSearchResultRecord(
            checkpointId: "sess:1",
            label: "search_completed",
            eventCursor: 0,
            result: synthetic,
            planHash: planHash);
        byte[] fullBytes = JsonSerializer.SerializeToUtf8Bytes(fullRecord);
        string fullJson = System.Text.Encoding.UTF8.GetString(fullBytes);
        Check(fullJson.Contains("\"plannedActions\"", StringComparison.Ordinal),
            "Full search_completed record must retain plannedActions.");

        object reusedRecord = CombatBugReportExporter.BuildCompactSearchResultRecord(
            checkpointId: "sess:2",
            label: "search_reused",
            eventCursor: 7,
            result: synthetic,
            planHash: planHash,
            reused: true,
            reusedCount: 12,
            referencedCheckpointId: "sess:1");
        byte[] reusedBytes = JsonSerializer.SerializeToUtf8Bytes(reusedRecord);
        string reusedJson = System.Text.Encoding.UTF8.GetString(reusedBytes);
        Check(!reusedJson.Contains("\"plannedActions\"", StringComparison.Ordinal)
            && !reusedJson.Contains("\"turnSetupChoices\"", StringComparison.Ordinal),
            "Compact search_reused record must NOT re-serialize plannedActions or turnSetupChoices.");
        Check(reusedJson.Contains("\"reused\":true", StringComparison.Ordinal)
            && reusedJson.Contains("\"reusedCount\":12", StringComparison.Ordinal)
            && reusedJson.Contains($"\"planHash\":\"{planHash}\"", StringComparison.Ordinal)
            && reusedJson.Contains("\"plannedActionCount\":150", StringComparison.Ordinal),
            $"Compact search_reused record missing required reuse metadata: {reusedJson}");
        Check(reusedBytes.Length * 10 < fullBytes.Length,
            $"Compact search_reused record ({reusedBytes.Length} B) must be >10x smaller than full record ({fullBytes.Length} B).");

        // Soft truncation at 8 MiB cap must stop appending cleanly without throwing or poisoning recording.complete
        List<object> entries = [];
        long totalBytes = 0;
        bool truncated = false;
        int droppedCount = 0;
        byte[] largeChunk = JsonSerializer.SerializeToUtf8Bytes(new { pad = new string('x', 1024 * 1024) });
        for (int i = 0; i < 10; i++)
        {
            CombatBugReportExporter.TryAppendSearchResultRecord(
                entries,
                ref totalBytes,
                ref truncated,
                ref droppedCount,
                largeChunk,
                maxEntries: CombatBugReportExporter.MaximumSearchResultEntries,
                maxBytes: CombatBugReportExporter.MaximumSearchResultBytes);
        }
        Check(truncated, "Exceeding 8 MiB search result log cap must set searchResultsTruncated=true.");
        Check(droppedCount >= 2, $"Expected >=2 dropped entries beyond 8 MiB cap, got {droppedCount}.");
        Check(entries.Count > 0 && totalBytes <= CombatBugReportExporter.MaximumSearchResultBytes,
            $"Entries must remain bounded <= 8 MiB (count={entries.Count}, bytes={totalBytes}).");
    }

    private static void VerifyPolicyChangePreviewInvalidation()
    {
        PlanAction[] actions = [new(PlanActionKind.PlayCard, Turn: 1, CardId: "STRIKE", TargetIndex: 0)];
        SolverResult stoppedResult = CreateSyntheticSolverResult(actions, startTurn: 1, combatEndedTurn: 2);
        SearchInteractionState interaction = new();
        interaction.ResetForSearch();
        long t0 = interaction.ProgressDisplay.StartedAtTick;

        SolverCurrentTurnPreview curTurnPreview = new(
            CandidateVersion: 7,
            Turn: 1,
            Actions: actions,
            HpLost: 0,
            HpRecovered: 0,
            EnemyHpLost: 6,
            EnergyLeft: 2,
            CombatEnded: false);
        SolverSpeculativeRoutePreview specPreview = new(
            CandidateVersion: 7,
            StartTurnNumber: 1,
            ProjectedBattlePotionCount: 2,
            ProjectedBattleHpLost: 0,
            CombatEnded: true,
            OnlyDeathRoutesFound: false,
            HasRisk: false,
            Turns: [])
        {
            Won = true,
            Survives = true,
        };
        SolverRouteAdoptionSeed staleSeed = new(
            candidateVersion: 7,
            actions: actions,
            materialize: () => stoppedResult);
        SolverProgress progress = new(
            StartTurnNumber: 1,
            CurrentTurnNumber: 1,
            CompletedTurnLayers: 1,
            PlayDepth: 1,
            ExpandedNodes: 500,
            ReviewedWorldlines: 500,
            MaxNodes: 10000,
            FrontierNodes: 10,
            EndedNodes: 1,
            ElapsedMilliseconds: 100,
            Phase: "正在搜索路线",
            CurrentTurnPreview: curTurnPreview,
            SpeculativeRoutePreview: specPreview,
            RouteAdoptionSeed: staleSeed,
            PhaseKind: SearchPhaseKind.EvaluatingPotions);

        interaction.PublishProgress(progress);
        Check(interaction.TryCreateDisplayProgress(t0 + 100, out _), "Stale progress should render before policy change.");
        interaction.RenderedRouteAdoptionSeed = staleSeed;
        interaction.PreserveStoppedResult(stoppedResult, new LiveCombatStamp("turn=1"), rootInputSequence: 1);

        Check(interaction.RenderedRouteAdoptionSeed != null
            && Volatile.Read(ref interaction.Progress)?.CurrentTurnPreview != null
            && Volatile.Read(ref interaction.Progress)?.SpeculativeRoutePreview != null
            && interaction.StoppedResult != null,
            "Precondition failed: stale adoption seed, previews, and stopped result must be populated.");

        // Simulate potion policy switch invalidation
        SolverController.InvalidateStalePreviewForInteraction(interaction);

        Check(interaction.RenderedRouteAdoptionSeed == null,
            "Policy change must immediately clear stale RenderedRouteAdoptionSeed.");
        Check(Volatile.Read(ref interaction.Progress) == null,
            "Policy change must immediately clear stale Progress (CurrentTurnPreview & SpeculativeRoutePreview).");
        Check(interaction.RenderedProgress == null,
            "Policy change must immediately clear stale RenderedProgress.");
        Check(interaction.StoppedResult == null,
            "Policy change must immediately clear stale StoppedResult.");
    }

    private static void VerifyPrePlayVictoryHardPotionBypassAndTailChoiceTruncation()
    {
        static HotSearchPolicy MakePolicy(SolverPotionPolicy effectivePolicy, ushort forcedMask, byte forcedCount, int minRequired)
        {
            object boxed = default(HotSearchPolicy);
            Type t = typeof(HotSearchPolicy);
            t.GetField(nameof(HotSearchPolicy.ConfiguredPotionPolicy))!.SetValue(boxed, effectivePolicy);
            t.GetField(nameof(HotSearchPolicy.EffectivePotionPolicy))!.SetValue(boxed, effectivePolicy);
            t.GetField(nameof(HotSearchPolicy.ForcedPotionSlotMask))!.SetValue(boxed, forcedMask);
            t.GetField(nameof(HotSearchPolicy.ForcedDirectiveCount))!.SetValue(boxed, forcedCount);
            t.GetField(nameof(HotSearchPolicy.MinimumRequiredPotionUses))!.SetValue(boxed, minRequired);
            return (HotSearchPolicy)boxed;
        }

        PotionStrategySnapshot forcedStrategy = new(
            SolverPotionPolicy.Smart,
            [
                new PotionSlotDirective(1, "VULNERABLE_POTION", SolverPotionDirective.Force),
                new PotionSlotDirective(2, "STRENGTH_POTION", SolverPotionDirective.Force),
            ]);
        HotSearchPolicy forcedHotPolicy = MakePolicy(
            SolverPotionPolicy.Smart,
            forcedMask: (1 << 1) | (1 << 2),
            forcedCount: 2,
            minRequired: 2);
        HotSearchPolicy requireOneHotPolicy = MakePolicy(
            SolverPotionPolicy.RequireAtLeastOne,
            forcedMask: 0,
            forcedCount: 0,
            minRequired: 1);

        HotRouteKey autoWinZeroPotion = new(
            Won: true, Survives: true, DeathSaveUseCount: 0, OutstandingStolen: 0, ForfeitsGold: false,
            StrategicHpDeficit: 0, OptionalPotionStrategicCost: 0, RawPotionStrategicCost: 0,
            GrowthHpCredit: 0, GrowthRewardCount: 0, CombatEndedTurn: 9, ProjectedBattleHpLost: 0,
            ProjectedBattlePotionCount: 0, ExplicitPotionCount: 0, PlayerHp: 60, EnemyHp: 0,
            Score: 1000, PotionMask: 0, AmbergrisCount: 0);
        HotRouteKey nonWinKey = autoWinZeroPotion with { Won = false, EnemyHp = 5 };
        HotRouteKey deadKey = autoWinZeroPotion with { Survives = false, PlayerHp = 0 };

        static bool ThrowsPotionUnsatisfied(Action action)
        {
            try { action(); return false; }
            catch (PotionPolicyUnsatisfiedException) { return true; }
        }

        // Without AutoPrePlay lethal bypass, hard constraints MUST still throw
        Check(ThrowsPotionUnsatisfied(() =>
            HotSearchCoordinator.ValidateHardPotionConstraints(
                in autoWinZeroPotion, hasBest: true, in forcedHotPolicy, forcedStrategy, allowPrePlayVictoryBypass: false)),
            "Forced potion policy without AutoPrePlay bypass must still throw PotionPolicyUnsatisfiedException.");
        Check(ThrowsPotionUnsatisfied(() =>
            HotSearchCoordinator.ValidateHardPotionConstraints(
                in autoWinZeroPotion, hasBest: true, in requireOneHotPolicy, new PotionStrategySnapshot(SolverPotionPolicy.RequireAtLeastOne, []), allowPrePlayVictoryBypass: false)),
            "RequireAtLeastOne without AutoPrePlay bypass must still throw PotionPolicyUnsatisfiedException.");

        // With AutoPrePlay lethal bypass (TurnSetup won before entering Play phase), surviving win MUST pass
        HotSearchCoordinator.ValidateHardPotionConstraints(
            in autoWinZeroPotion, hasBest: true, in forcedHotPolicy, forcedStrategy, allowPrePlayVictoryBypass: true);
        HotSearchCoordinator.ValidateHardPotionConstraints(
            in autoWinZeroPotion, hasBest: true, in requireOneHotPolicy, new PotionStrategySnapshot(SolverPotionPolicy.RequireAtLeastOne, []), allowPrePlayVictoryBypass: true);

        // Even with bypass flag set, non-victory or death routes MUST still throw
        Check(ThrowsPotionUnsatisfied(() =>
            HotSearchCoordinator.ValidateHardPotionConstraints(
                in nonWinKey, hasBest: true, in forcedHotPolicy, forcedStrategy, allowPrePlayVictoryBypass: true)),
            "Non-victory route must never bypass hard potion constraint.");
        Check(ThrowsPotionUnsatisfied(() =>
            HotSearchCoordinator.ValidateHardPotionConstraints(
                in deadKey, hasBest: true, in forcedHotPolicy, forcedStrategy, allowPrePlayVictoryBypass: true)),
            "Non-surviving route must never bypass hard potion constraint.");

        // Lockstep tail-choice truncation filter: ONLY exact end-of-stream cursor=N/N matches
        Check(PlayerBeatReplayRunner.IsTailChoiceTruncation(
                new InvalidDataException("recorded_choice_missing:cursor=87/87"), totalEvents: 87),
            "Exact end-of-stream recorded_choice_missing:cursor=87/87 must classify as tail_choice_truncated.");
        Check(PlayerBeatReplayRunner.IsTailChoiceTruncation(
                new InvalidDataException("recorded_choice_missing:cursor=1/1"), totalEvents: 1),
            "Exact end-of-stream cursor=1/1 (Turn 1 choice) must classify as tail_choice_truncated.");
        Check(!PlayerBeatReplayRunner.IsTailChoiceTruncation(
                new InvalidDataException("recorded_choice_missing:cursor=12/87"), totalEvents: 87),
            "Mid-stream missing choice cursor=12/87 must stay hard error.");
        Check(!PlayerBeatReplayRunner.IsTailChoiceTruncation(
                new InvalidDataException("recorded_choice_order_mismatch:cursor=87 actual_event=GameAction"), totalEvents: 87),
            "Choice order mismatch must stay hard error.");
        Check(!PlayerBeatReplayRunner.IsTailChoiceTruncation(
                new InvalidOperationException("recorded_choice_missing:cursor=87/87"), totalEvents: 87),
            "Non-InvalidDataException must stay hard error.");
    }

    private static SolverResult CreateSyntheticSolverResult(PlanAction[] actions, int startTurn, int combatEndedTurn)
    {
        SolverResult r = (SolverResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SolverResult));
        Type t = typeof(SolverResult);
        void SetProp(string name, object? value)
        {
            var prop = t.GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var backing = t.GetField($"<{name}>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (backing != null) backing.SetValue(r, value);
            else prop.SetValue(r, value);
        }

        SelectedSearchPlan bestNode = (SelectedSearchPlan)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SelectedSearchPlan));
        typeof(SelectedSearchPlan).GetField("<Actions>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(bestNode, actions);

        SetProp(nameof(SolverResult.BestNode), bestNode);
        SetProp(nameof(SolverResult.StartTurnNumber), startTurn);
        SetProp(nameof(SolverResult.CombatEndedTurn), combatEndedTurn);
        SetProp(nameof(SolverResult.TurnSetupChoices), Array.Empty<PlanCardChoice>());
        SetProp(nameof(SolverResult.ResultScope), SolverResultScope.SearchCompletion);
        SetProp(nameof(SolverResult.BoundaryReason), SearchBoundaryReason.None);
        return r;
    }

    private static void VerifySearchRetention()
    {
        VerifyPackedRelocation();
        VerifyStructuralHash();
        VerifyExtraTurnSeatProtection();
        VerifyStructuralSpilloverPreference();
        VerifyTtDominance();
        VerifyWidenAfterPrefixMonotonicity();
        VerifyTacticalSigAndBucketRetention();
        VerifyCoordinatorGuards();
        Check(HotSearchCoordinator.CanWidenZeroPaid(true, SolverPotionPolicy.Smart, 0, false, 1)
            && !HotSearchCoordinator.CanWidenZeroPaid(true, SolverPotionPolicy.Smart, 0, false, 0)
            && !HotSearchCoordinator.CanWidenZeroPaid(false, SolverPotionPolicy.Smart, 0, false, 1)
            && !HotSearchCoordinator.CanWidenZeroPaid(true, SolverPotionPolicy.RequireAtLeastOne, 0, false, 1)
            && !HotSearchCoordinator.CanWidenZeroPaid(true, SolverPotionPolicy.Smart, 2, false, 1)
            && !HotSearchCoordinator.CanWidenZeroPaid(true, SolverPotionPolicy.Smart, 0, true, 1),
            "Zero-paid portfolio eligibility disagrees with the potion ledger or root constraints.");
    }

    private static void VerifyExtraTurnSeatProtection()
    {
        // Case A: ExtraTurn candidate's (bucket=0, ds=false) partition has only 1 seat and it is Top-1.
        // Fallback MUST NOT evict Bucket 1's sole survivor or Top-1.
        using (HotNodeArena arena = new())
        using (HotBeamRetention retention = new())
        {
            int b0Top1 = arena.AddNode(new HotSearchNode { Score = 1000, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 30, Hash = new HotHash128(1, 0) });
            int b0Extra = arena.AddNode(new HotSearchNode { Score = 900, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 30, Flags = HotNodeFlags.TookExtraTurn, Hash = new HotHash128(2, 0) });
            int b1Best = arena.AddNode(new HotSearchNode { Score = 500, ExplicitPotionCount = 1, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 30, Hash = new HotHash128(3, 0) });
            int b1Other = arena.AddNode(new HotSearchNode { Score = 400, ExplicitPotionCount = 1, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 30, Hash = new HotHash128(4, 0) });

            ReadOnlySpan<int> cands = [b0Top1, b0Extra, b1Best, b1Other];
            Span<int> output = stackalloc int[2];
            int kept = retention.PruneLayer(cands, arena, beamWidth: 2, output, isTurnBoundary: true);
            Check(kept == 2 && output[0] == b0Top1 && output[1] == b1Best,
                $"ExtraTurn fallback violated Top-1 or cross-bucket quota: kept={kept}, out=[{output[0]}, {output[1]}].");
        }

        // Case B: Death-save ExtraTurn candidate when only clean seats exist (rescueQuota == 0) MUST NOT leak into clean seats.
        using (HotNodeArena arena = new())
        using (HotBeamRetention retention = new())
        {
            int c1 = arena.AddNode(new HotSearchNode { Score = 1000, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 30, Hash = new HotHash128(11, 0) });
            int c2 = arena.AddNode(new HotSearchNode { Score = 800, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 45, EnemyHp = 35, Hash = new HotHash128(12, 0) });
            int c3 = arena.AddNode(new HotSearchNode { Score = 700, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 40, EnemyHp = 40, Hash = new HotHash128(13, 0) });
            int dsExtra = arena.AddNode(new HotSearchNode { Score = 100, ExplicitPotionCount = 0, DeathSaveUseCount = 1, PlayerHp = 20, EnemyHp = 30, Flags = HotNodeFlags.TookExtraTurn, Hash = new HotHash128(14, 0) });

            ReadOnlySpan<int> cands = [c1, c2, c3, dsExtra];
            Span<int> output = stackalloc int[2];
            int kept = retention.PruneLayer(cands, arena, beamWidth: 2, output, isTurnBoundary: true);
            Check(kept == 2 && arena.GetRef(output[0]).DeathSaveUseCount == 0 && arena.GetRef(output[1]).DeathSaveUseCount == 0,
                $"Death-save ExtraTurn leaked into clean beam seats: out=[{output[0]}, {output[1]}].");
        }

        // Case C: Same (bucket, deathSave) partition has a non-Top-1 seat -> replace worst non-Top-1 seat in that partition.
        using (HotNodeArena arena = new())
        using (HotBeamRetention retention = new())
        {
            int n1 = arena.AddNode(new HotSearchNode { Score = 1000, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 50, EnemyHp = 20, Hash = new HotHash128(21, 0) });
            int n2 = arena.AddNode(new HotSearchNode { Score = 900, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 49, EnemyHp = 21, Hash = new HotHash128(22, 0) });
            int n3 = arena.AddNode(new HotSearchNode { Score = 800, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 48, EnemyHp = 22, Hash = new HotHash128(23, 0) });
            int extra = arena.AddNode(new HotSearchNode { Score = 700, ExplicitPotionCount = 0, DeathSaveUseCount = 0, PlayerHp = 47, EnemyHp = 23, Flags = HotNodeFlags.TookExtraTurn, Hash = new HotHash128(24, 0) });

            ReadOnlySpan<int> cands = [n1, n2, n3, extra];
            Span<int> output = stackalloc int[3];
            int kept = retention.PruneLayer(cands, arena, beamWidth: 3, output, isTurnBoundary: true);
            Check(kept == 3 && output[0] == n1 && output[1] == n2 && output[2] == extra,
                $"ExtraTurn same-partition replacement failed: kept={kept}, out=[{output[0]}, {output[1]}, {output[2]}].");
        }
    }

    private static void VerifyStructuralSpilloverPreference()
    {
        using HotNodeArena arena = new();
        using HotBeamRetention retention = new();

        // All candidates share identical coarse tactical signature fields; only StructuralHash and Score differ.
        int a1 = arena.AddNode(new HotSearchNode { Score = 600, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x1111_0000_0000_0001UL, Hash = new HotHash128(1, 0) });
        int a2 = arena.AddNode(new HotSearchNode { Score = 500, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x1111_0000_0000_0001UL, Hash = new HotHash128(2, 0) });
        int b1 = arena.AddNode(new HotSearchNode { Score = 400, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x2222_0000_0000_0002UL, Hash = new HotHash128(3, 0) });
        int c1 = arena.AddNode(new HotSearchNode { Score = 300, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x3333_0000_0000_0003UL, Hash = new HotHash128(4, 0) });
        int c2 = arena.AddNode(new HotSearchNode { Score = 200, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x3333_0000_0000_0003UL, Hash = new HotHash128(5, 0) });
        int d1 = arena.AddNode(new HotSearchNode { Score = 100, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0x4444_0000_0000_0004UL, Hash = new HotHash128(6, 0) });

        // Quota 3 over [A1, A2, B1, C1] MUST pick [A1, B1, C1] rather than duplicating A2 over unseen C1.
        ReadOnlySpan<int> four = [a1, a2, b1, c1];
        Span<int> out3 = stackalloc int[3];
        int kept3 = retention.PruneLayer(four, arena, beamWidth: 3, out3, isTurnBoundary: true);
        Check(kept3 == 3 && out3[0] == a1 && out3[1] == b1 && out3[2] == c1,
            $"Spillover selected duplicate A2 ahead of unseen C1: out=[{out3[0]}, {out3[1]}, {out3[2]}].");

        // Quota 4 over [A1, A2, B1, C1, C2, D1] MUST pick all 4 distinct structures [A1, B1, C1, D1] with 0 extra heap alloc.
        ReadOnlySpan<int> six = [a1, a2, b1, c1, c2, d1];
        Span<int> out4 = stackalloc int[4];
        int z1 = arena.AddNode(new HotSearchNode { Score = 600, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(11, 0) });
        int z2 = arena.AddNode(new HotSearchNode { Score = 500, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(12, 0) });
        int z3 = arena.AddNode(new HotSearchNode { Score = 400, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(13, 0) });
        int z4 = arena.AddNode(new HotSearchNode { Score = 300, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(14, 0) });
        int z5 = arena.AddNode(new HotSearchNode { Score = 200, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(15, 0) });
        int z6 = arena.AddNode(new HotSearchNode { Score = 100, Turn = 1, PlayerHp = 50, EnemyHp = 40, StructuralHash = 0UL, Hash = new HotHash128(16, 0) });
        ReadOnlySpan<int> sixNoStruct = [z1, z2, z3, z4, z5, z6];
        retention.PrepareMember(6, 6);
        _ = retention.PruneLayer(sixNoStruct, arena, beamWidth: 4, out4, isTurnBoundary: true);
        long baseBefore = GC.GetAllocatedBytesForCurrentThread();
        _ = retention.PruneLayer(sixNoStruct, arena, beamWidth: 4, out4, isTurnBoundary: true);
        long baseAlloc = GC.GetAllocatedBytesForCurrentThread() - baseBefore;

        _ = retention.PruneLayer(six, arena, beamWidth: 4, out4, isTurnBoundary: true);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int kept4 = retention.PruneLayer(six, arena, beamWidth: 4, out4, isTurnBoundary: true);
        long structAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Check(structAlloc <= baseAlloc, $"Structural spillover added {structAlloc - baseAlloc} managed bytes (base={baseAlloc}, struct={structAlloc}).");
        Check(kept4 == 4 && out4[0] == a1 && out4[1] == b1 && out4[2] == c1 && out4[3] == d1,
            $"Multi-slot spillover failed to prefer unseen StructuralHash D1 over duplicate C2: out=[{out4[0]}, {out4[1]}, {out4[2]}, {out4[3]}].");

        // Quota 4 over [A1, A2, B1, C1, C2] (only 3 distinct structures) MUST still fill all 4 slots (no wasted slots).
        ReadOnlySpan<int> fiveDup = [a1, a2, b1, c1, c2];
        Span<int> out5 = stackalloc int[5];
        int kept5 = retention.PruneLayer(fiveDup, arena, beamWidth: 4, out5, isTurnBoundary: true);
        Check(kept5 == 4 && out5[0] == a1 && out5[1] == a2 && out5[2] == b1 && out5[3] == c1,
            $"Spillover fallback failed to backfill duplicate A2 after exhausting distinct structures: out=[{out5[0]}, {out5[1]}, {out5[2]}, {out5[3]}].");
    }

    private static void VerifyCoordinatorGuards()
    {
        // P1-3: 0-paid portfolio member MUST NOT certify when portfolio allows paid potions (even when paidPotions == false).
        Check(!HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: false, portfolioAllowsPaid: true, allowPaid: false),
            "0-paid member falsely certified a non-Smart portfolio that allows paid potions.");
        Check(!HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: true, portfolioAllowsPaid: true, allowPaid: false),
            "0-paid member falsely certified a Smart portfolio that allows paid potions.");
        Check(!HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: true, portfolioAllowsPaid: false, allowPaid: false),
            "Unverified Smart 0-potion pass falsely certified when root has searchable potions.");
        Check(HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: false, portfolioAllowsPaid: true, allowPaid: true)
            && HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: true, portfolioAllowsPaid: true, allowPaid: true)
            && HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: true, paidPotions: false, portfolioAllowsPaid: false, allowPaid: false)
            && !HotSearchCoordinator.CanCertifyPortfolioPass(wasLosslesslyExhausted: false, paidPotions: false, portfolioAllowsPaid: false, allowPaid: false),
            "Portfolio certification guard disagreed on full-space or non-exhausted passes.");

        // P1-4: Stage 3 widen hitting TimeLimit MUST NOT mark PracticalCompletion.
        Check(!HotSearchCoordinator.ShouldMarkPracticalAfterStage3Widen(SearchStopReason.TimeLimit, smallTreeWin: true)
            && HotSearchCoordinator.ShouldMarkPracticalAfterStage3Widen(SearchStopReason.PrunedFrontierExhausted, smallTreeWin: true)
            && HotSearchCoordinator.ShouldMarkPracticalAfterStage3Widen(SearchStopReason.PostVictoryTurnLimit, smallTreeWin: true)
            && !HotSearchCoordinator.ShouldMarkPracticalAfterStage3Widen(SearchStopReason.PrunedFrontierExhausted, smallTreeWin: false),
            "Stage 3 widen PracticalCompletion guard failed to reject TimeLimit or honor deterministic completion.");

        // UX clean zero-loss W640 stop: deterministic, honors BurningBlood full-HP cap, protects wounded/growth/paid/loss fights.
        PostCombatRelicHealProfile noHeal = default;
        PostCombatRelicHealProfile burningBlood = new(6, 0, 0);
        HotRouteKey cleanZero = new(
            Won: true, Survives: true, DeathSaveUseCount: 0, OutstandingStolen: 0, ForfeitsGold: false,
            StrategicHpDeficit: 0, OptionalPotionStrategicCost: 0, RawPotionStrategicCost: 0,
            GrowthHpCredit: 0, GrowthRewardCount: 0, CombatEndedTurn: 4, ProjectedBattleHpLost: 0,
            ProjectedBattlePotionCount: 0, ExplicitPotionCount: 0, PlayerHp: 52, EnemyHp: 0, Score: 0,
            PotionMask: 0, AmbergrisCount: 0)
        {
            HasCentiPrecision = true,
            NetPersistentHpDeltaCenti = 0,
            OptionalPaidPotionCount = 0,
            EndPlayerMaxHp = 76,
            AllGrowthTargetsSatisfied = true,
            AllRelicTargetsSatisfied = true,
        };
        Check(HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in cleanZero, true, true, false, 0, 76, BossHpRelief.None, noHeal),
            "Clean 0h/0p V=0 victory should stop widening after W640.");

        // dev-10-style Ironclad: 4h raw loss absorbed by Burning Blood (+6) back to 80/80 MaxHP -> no persistent upside left.
        HotRouteKey burningBloodCapped = cleanZero with { ProjectedBattleHpLost = 4, PlayerHp = 76, EndPlayerMaxHp = 80 };
        Check(HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in burningBloodCapped, true, true, false, 0, 80, BossHpRelief.None, burningBlood),
            "BurningBlood-capped 80/80 V=0 victory should stop widening after W640.");

        // PB-061-style wounded Ironclad: 2h raw loss with Burning Blood ends at 78/108 (< MaxHP) -> still has HP upside!
        HotRouteKey woundedHeadroom = cleanZero with { ProjectedBattleHpLost = 2, PlayerHp = 72, EndPlayerMaxHp = 108, NetPersistentHpDeltaCenti = 1000, StrategicHpDeficit = -10 };
        Check(!HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in woundedHeadroom, true, true, false, 0, 104, BossHpRelief.None, burningBlood),
            "Wounded fight with raw HP loss below MaxHP must keep widening.");

        // Paid potion, persistent loss, growth card, or Alchemize must keep widening.
        HotRouteKey paidWin = cleanZero with { OptionalPaidPotionCount = 1 };
        HotRouteKey centiLoss = cleanZero with { NetPersistentHpDeltaCenti = -35 };
        HotRouteKey withGrowth = cleanZero with { GrowthRewardCount = 1 };
        Check(!HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in paidWin, true, true, false, 0, 76, BossHpRelief.None, noHeal)
            && !HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in centiLoss, true, true, false, 0, 76, BossHpRelief.None, noHeal)
            && !HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in withGrowth, true, true, false, 0, 76, BossHpRelief.None, noHeal)
            && !HotSearchCoordinator.HasCleanZeroLossPortfolioWin(true, in cleanZero, true, true, true, 0, 76, BossHpRelief.None, noHeal),
            "Paid-potion, centi-loss, growth, or Alchemize win must not stop widening early.");

        // W6 Codex P1-1: realized post-step optional potion cost cap (dynamic RegenPotion & generated potions) without harming forced/uncapped.
        ushort[] powerIdMap = new ushort[(int)HotPowerId.RegenPower + 1];
        powerIdMap[(int)HotPowerId.RegenPower] = 1;
        Dictionary<string, ushort> emptyStrMap = new(StringComparer.Ordinal);
        Dictionary<ushort, byte> emptyRelicMap = new();
        HotRules minRules = new()
        {
            Cards = [],
            Powers =
            [
                null!,
                new HotPowerDef
                {
                    DefId = 1,
                    PowerId = HotPowerId.RegenPower,
                    Entry = "REGEN_POWER",
                    Type = PowerType.Buff,
                    HookMask = HotHookMask.None,
                    CanHealPlayer = true,
                    HasRelevantTurnStartAmount = false,
                    HasRelevantSkipDurationTick = false,
                    SetupWeight = 0,
                    OrderedVarNames = [],
                    DefaultVarValues = [],
                },
            ],
            Relics = [],
            Potions =
            [
                null!,
                new HotPotionDef
                {
                    DefId = 1,
                    PotionId = HotCustomPotionId.RegenPotion,
                    Entry = "REGEN_POTION",
                    Rarity = PotionRarity.Uncommon,
                    Target = TargetType.Self,
                    CanHealPlayer = true,
                    CanGenerateUnknown = false,
                    IsCombatUsable = true,
                },
                new HotPotionDef
                {
                    DefId = 2,
                    PotionId = HotCustomPotionId.BlockPotion,
                    Entry = "BLOCK_POTION",
                    Rarity = PotionRarity.Common,
                    Target = TargetType.Self,
                    CanHealPlayer = false,
                    CanGenerateUnknown = false,
                    IsCombatUsable = true,
                },
            ],
            Orbs = [],
            Enchantments = [],
            Afflictions = [],
            Monsters = [],
            EffectOps = [],
            MonsterMachines = [],
            PowerDefIdByPowerId = powerIdMap,
            ActiveRelicDefIds = [],
            ActiveRelics = [],
            StatefulRelicOrder = [],
            TrackedRelicOrder = [],
            RelicHooksByBit = [],
            RelicDefIdToStateSlot = emptyRelicMap,
            StaticRelicHookMask = 0UL,
            RulesSnapshot = new HotCombatRulesSnapshot(GameMode.Standard, 0, 0UL, null),
            MaxHandSize = 10,
            EncounterGoldForfeited = false,
            BaseMaxEnergy = 3,
            BaseHandDraw = 5,
            EnemySlotNames = [],
            EnemyMonsterEntries = [],
            RootPets = [],
            RootAllyOwnerSlots = [],
            CoverageManifest = new HotCoverageManifest
            {
                SupportedCardDefs = [],
                SupportedPowerDefs = [],
                SupportedRelicDefs = [],
                SupportedMonsterDefs = [],
                IsRootFullySupported = true,
                UnsupportedReasons = [],
            },
            CardDefIdByEntry = emptyStrMap,
            PowerDefIdByEntry = emptyStrMap,
            RelicDefIdByEntry = emptyStrMap,
            MonsterDefIdByEntry = emptyStrMap,
        };
        HotSearchPolicy regenPolicy = new(
            relicTargets: null,
            effectiveGrowthBudgets: default,
            requiredGrowthCounts: null,
            postCombatRelicHeal: default,
            potionCarryHp: [0, 22, 12],
            forcedPotionSlotMask: 0b0010,
            forcedRootPotionDefs: [0, 2]);
        CombatHotState beforeRegen = default;
        beforeRegen.PotionSlotCount = 2;
        beforeRegen.Potions[0] = 1; // RegenPotion
        beforeRegen.Potions[1] = 2; // BlockPotion (forced)
        beforeRegen.PowerCount = 1;
        beforeRegen.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 3 };
        CombatHotState afterRegen = beforeRegen;
        afterRegen.Potions[0] = 0;
        short[] rootCosts = [22, 12];
        int rootRegenSpend = HotPotionPolicy.ComputePotionSpendHp(in beforeRegen, in afterRegen, 0, minRules, rootCosts, in regenPolicy);
        Check(rootRegenSpend == 31, $"Expected RegenPotion with 3 Regen stacks to cost 31 HP, got {rootRegenSpend}.");
        Check(HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(0, rootRegenSpend, optionalPaidCountDelta: 1, maxOptionalPotionStrategicCost: 22),
            "Root RegenPotion exceeding cap after post-step recompute must be rejected.");
        beforeRegen.CombatGeneratedPotionMask = 0b0001;
        int genRegenSpend = HotPotionPolicy.ComputePotionSpendHp(in beforeRegen, in afterRegen, 0, minRules, rootCosts, in regenPolicy);
        Check(genRegenSpend == 9, $"Expected generated RegenPotion with 3 Regen stacks to have net spend 9 HP, got {genRegenSpend}.");
        Check(HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(0, genRegenSpend, optionalPaidCountDelta: 1, maxOptionalPotionStrategicCost: 8),
            "Generated RegenPotion exceeding cap must be rejected.");
        Check(!HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(22, 0, optionalPaidCountDelta: 0, maxOptionalPotionStrategicCost: 0)
            && !HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(22, rootRegenSpend, optionalPaidCountDelta: 1, maxOptionalPotionStrategicCost: -1)
            && !HotPotionPolicy.ExceedsOptionalPotionStrategicCostCap(0, 0, optionalPaidCountDelta: 1, maxOptionalPotionStrategicCost: 0),
            "Forced slots, uncapped policies, and zero-net-cost generated potions must never be rejected.");

        // 1.0.7 Bug #6: generated potions respect explicit PotionThresholds overrides & EntropicBrew relaxes 1-potion deadlock.
        PotionHpThresholds genOverrides = PotionHpThresholds.Default
            .WithOverride("REGEN_POTION", 10)
            .WithOverride("BLOCK_POTION", 15);
        HotSearchPolicy overriddenGenPolicy = new(
            relicTargets: null,
            effectiveGrowthBudgets: default,
            requiredGrowthCounts: null,
            postCombatRelicHeal: default,
            potionCarryHp: [0, 10, 15],
            potionThresholds: genOverrides,
            entropicBrewSlotMask: 0b0010);
        int genRegenOverriddenSpend = HotPotionPolicy.ComputePotionSpendHp(
            in beforeRegen, in afterRegen, 0, minRules, rootCosts, in overriddenGenPolicy);
        Check(genRegenOverriddenSpend == 0,
            $"Generated RegenPotion with explicit override=10 must skip dynamic 31 HP surcharge and have 0 extra spend, got {genRegenOverriddenSpend}.");
        int genRegenKeptCredit = HotPotionPolicy.InventoryCreditHp(in beforeRegen, emptySlots: 0, in overriddenGenPolicy);
        Check(genRegenKeptCredit == 10,
            $"Kept generated RegenPotion with override=10 must credit 10 HP inventory value, got {genRegenKeptCredit}.");
        long threshFpAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        ulong fpNoThresh = regenPolicy.ComputeEvalCacheFingerprint();
        ulong fpWithThresh = overriddenGenPolicy.ComputeEvalCacheFingerprint();
        long threshFpAllocAfter = GC.GetAllocatedBytesForCurrentThread() - threshFpAllocBefore;
        Check(threshFpAllocAfter == 0, $"ComputeEvalCacheFingerprint with PotionThresholds allocated {threshFpAllocAfter} bytes.");
        Check(fpNoThresh != fpWithThresh, "PotionThresholds overrides must distinguish eval cache fingerprint.");

        // EntropicBrew consumed (bit 1) unlocks generated potion at slot 0 under maxOptionalPaidPotions == 1,
        // while keeping non-Entropic generated potions, second root paid potions, and maxOptionalPaidPotions == 0 blocked.
        CombatHotState afterEntropic = default;
        afterEntropic.PotionSlotCount = 2;
        afterEntropic.Potions[0] = 2; // generated BlockPotion
        afterEntropic.Potions[1] = 0;
        afterEntropic.CombatGeneratedPotionMask = 0b0001;
        Check(HotPotionPolicy.TryClassifyPotionUseForPass(
                in afterEntropic, 0, 2, minRules, rootCosts, in overriddenGenPolicy,
                allowPaidOptionalPotions: true, allowZeroCostOptionalPotions: true, allowForcedPotions: false,
                currentExplicitPotionCount: 1, maxPotionUses: -1,
                out bool entGenIsGen, out _, out _, out byte entGenPaidDelta, out _,
                currentOptionalPaidPotionCount: 1, maxOptionalPaidPotions: 1,
                currentPotionStrategicCost: 18, maxOptionalPotionStrategicCost: 27,
                currentPotionMask: 0b0010)
            && entGenIsGen && entGenPaidDelta == 1,
            "Generated potion after consuming root EntropicBrew must be admitted under maxOptionalPaidPotions == 1.");
        Check(!HotPotionPolicy.TryClassifyPotionUseForPass(
                in afterEntropic, 0, 2, minRules, rootCosts, in overriddenGenPolicy,
                allowPaidOptionalPotions: true, allowZeroCostOptionalPotions: true, allowForcedPotions: false,
                currentExplicitPotionCount: 1, maxPotionUses: -1,
                out _, out _, out _, out _, out _,
                currentOptionalPaidPotionCount: 1, maxOptionalPaidPotions: 1,
                currentPotionStrategicCost: 9, maxOptionalPotionStrategicCost: 27,
                currentPotionMask: 0b0000),
            "Generated potion without root EntropicBrew consumption must stay blocked at maxOptionalPaidPotions == 1.");
        Check(!HotPotionPolicy.TryClassifyPotionUseForPass(
                in afterEntropic, 0, 2, minRules, rootCosts, in overriddenGenPolicy,
                allowPaidOptionalPotions: true, allowZeroCostOptionalPotions: true, allowForcedPotions: false,
                currentExplicitPotionCount: 1, maxPotionUses: -1,
                out _, out _, out _, out _, out _,
                currentOptionalPaidPotionCount: 1, maxOptionalPaidPotions: 0,
                currentPotionStrategicCost: 18, maxOptionalPotionStrategicCost: 27,
                currentPotionMask: 0b0010),
            "maxOptionalPaidPotions == 0 must never allow generated paid potions even after EntropicBrew.");
        CombatHotState rootSecondPotion = afterEntropic;
        rootSecondPotion.CombatGeneratedPotionMask = 0;
        Check(!HotPotionPolicy.TryClassifyPotionUseForPass(
                in rootSecondPotion, 0, 2, minRules, rootCosts, in overriddenGenPolicy,
                allowPaidOptionalPotions: true, allowZeroCostOptionalPotions: true, allowForcedPotions: false,
                currentExplicitPotionCount: 1, maxPotionUses: -1,
                out _, out _, out _, out _, out _,
                currentOptionalPaidPotionCount: 1, maxOptionalPaidPotions: 1,
                currentPotionStrategicCost: 18, maxOptionalPotionStrategicCost: 40,
                currentPotionMask: 0b0010),
            "Second root paid potion must still be blocked under maxOptionalPaidPotions == 1 even after EntropicBrew.");

        // Forced EntropicBrew with 0 optional root potions must still unlock Smart paid pass for generated outputs (unless Sozu or Disabled).
        HotSearchPolicy forcedEntropicPolicy = new(
            relicTargets: null,
            effectiveGrowthBudgets: default,
            requiredGrowthCounts: null,
            postCombatRelicHeal: default,
            potionCarryHp: [0, 22, 12],
            forcedPotionSlotMask: 0b0010,
            forcedRootPotionDefs: [0, 2],
            entropicBrewSlotMask: 0b0010,
            effectivePotionPolicy: SolverPotionPolicy.Smart,
            hasSozu: false);
        HotSearchPolicy forcedEntropicSozu = new(
            relicTargets: null,
            effectiveGrowthBudgets: default,
            requiredGrowthCounts: null,
            postCombatRelicHeal: default,
            potionCarryHp: [0, 22, 12],
            forcedPotionSlotMask: 0b0010,
            forcedRootPotionDefs: [0, 2],
            entropicBrewSlotMask: 0b0010,
            effectivePotionPolicy: SolverPotionPolicy.Smart,
            hasSozu: true);
        HotSearchPolicy forcedEntropicDisabled = new(
            relicTargets: null,
            effectiveGrowthBudgets: default,
            requiredGrowthCounts: null,
            postCombatRelicHeal: default,
            potionCarryHp: [0, 22, 12],
            forcedPotionSlotMask: 0b0010,
            forcedRootPotionDefs: [0, 2],
            entropicBrewSlotMask: 0b0010,
            effectivePotionPolicy: SolverPotionPolicy.Disabled,
            hasSozu: false);
        HotRouteKey cleanBaseline = default(HotRouteKey) with
        {
            Won = true,
            Survives = true,
            PotionMask = 0b0010,
            ExplicitPotionCount = 1,
        };
        Check(forcedEntropicPolicy.HasForcedEntropicBrew
            && HotPotionPolicy.ShouldRunSmartPotionPass(in cleanBaseline, in forcedEntropicPolicy)
            && HotPotionPolicy.CanAnyPaidPotionImproveOn(in cleanBaseline, in forcedEntropicPolicy)
            && !HotPotionPolicy.ShouldRunSmartPotionPass(in cleanBaseline, in forcedEntropicSozu)
            && !HotPotionPolicy.ShouldRunSmartPotionPass(in cleanBaseline, in forcedEntropicDisabled),
            "Forced EntropicBrew (without Sozu/Disabled) must unlock Smart paid pass for its generated potions.");

        // W6 Codex P1-2: choice/branch truncation (e.g. Stage 2 Turn-1 25->24) must mark prefixPruned for widen gating.
        Check(!HotSearchCoordinator.IsPrefixPruned(default)
            && HotSearchCoordinator.IsPrefixPruned(new HotWaveStats { BranchTruncations = 1 }),
            "BranchTruncations > 0 must be included in prefixPruned widening check.");

        // W6 Codex P2-1: eval cache fingerprint includes exact relic/growth targets with 0 heap alloc, and clean rollout key includes forced Pilot B eligibility.
        HotSearchPolicy relicRangeA = new([new(RelicCounterId.PenNib, 0, 10, 8, 9, 1, 15)], default, null, default);
        HotSearchPolicy relicRangeB = new([new(RelicCounterId.PenNib, 0, 10, 9, 9, 1, 15)], default, null, default);
        HotSearchPolicy relicAllowC = new([new(RelicCounterId.PenNib, 0, 10, 8, 9, 1, 20)], default, null, default);
        HotSearchPolicy growthReqA = new(null, new GrowthValues(Feed: 15), [0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0], default);
        HotSearchPolicy growthReqB = new(null, new GrowthValues(Feed: 15), [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0], default);
        HotSearchPolicy growthBudC = new(null, new GrowthValues(Feed: 25), [0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0], default);
        long fpAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        ulong fpRA = relicRangeA.ComputeEvalCacheFingerprint();
        ulong fpRB = relicRangeB.ComputeEvalCacheFingerprint();
        ulong fpRC = relicAllowC.ComputeEvalCacheFingerprint();
        ulong fpGA = growthReqA.ComputeEvalCacheFingerprint();
        ulong fpGB = growthReqB.ComputeEvalCacheFingerprint();
        ulong fpGC = growthBudC.ComputeEvalCacheFingerprint();
        long fpAllocAfter = GC.GetAllocatedBytesForCurrentThread() - fpAllocBefore;
        Check(fpAllocAfter == 0, $"ComputeEvalCacheFingerprint allocated {fpAllocAfter} bytes.");
        Check(fpRA != fpRB && fpRA != fpRC && fpRB != fpRC, "Relic target range/allowance changes must alter eval cache fingerprint.");
        Check(fpGA != fpGB && fpGA != fpGC && fpGB != fpGC, "Growth required count/budget changes must alter eval cache fingerprint.");
        Check(HotRolloutEvaluator.RequiresForcedPilotB(parentPotionMask: 0b0000, minRules, in regenPolicy)
            && !HotRolloutEvaluator.RequiresForcedPilotB(parentPotionMask: 0b0010, minRules, in regenPolicy),
            "Forced potion path mask must determine clean rollout Pilot B eligibility.");
        HotHash128 sampleHash = new(0x1234_5678_9ABC_DEF0UL, 0x0FED_CBA9_8765_4321UL);
        HotRolloutEvaluator.ComputeRolloutCacheKeys(in sampleHash, fpRA, forcePilotB: false, out ulong kLo0, out ulong kHi0);
        HotRolloutEvaluator.ComputeRolloutCacheKeys(in sampleHash, fpRA, forcePilotB: true, out ulong kLo1, out ulong kHi1);
        Check(kLo0 != kLo1 || kHi0 != kHi1, "Clean rollout cache key must distinguish forced Pilot B eligibility.");

        // W6 Codex P2-3: suffix LNS dedup key must include effective nodeQuota and turnHorizon.
        var tabuT1Key = HotSearchCoordinator.BuildSuffixJobKey(in sampleHash, 0, 0, true, HotEvalMode.Balanced, 480, true, false, false, 0, nodeQuota: 48_000, turnHorizon: 0);
        var primaryT1Key = HotSearchCoordinator.BuildSuffixJobKey(in sampleHash, 0, 0, true, HotEvalMode.Balanced, 480, true, false, false, 0, nodeQuota: 200_000, turnHorizon: 0);
        var lockedHorizonKey = HotSearchCoordinator.BuildSuffixJobKey(in sampleHash, 0, 0, true, HotEvalMode.Balanced, 480, true, false, false, 0, nodeQuota: 200_000, turnHorizon: 18);
        var primaryT1Dup = HotSearchCoordinator.BuildSuffixJobKey(in sampleHash, 0, 0, true, HotEvalMode.Balanced, 480, true, false, false, 0, nodeQuota: 200_000, turnHorizon: 0);
        Check(!tabuT1Key.Equals(primaryT1Key) && !primaryT1Key.Equals(lockedHorizonKey) && primaryT1Key.Equals(primaryT1Dup),
            "Suffix LNS dedup key must distinguish nodeQuota and turnHorizon while preserving exact duplicates.");
    }

    private static void VerifyStructuralHash()
    {
        CombatHotState baseState = BuildPopulated30CardState(uidOffset: 0, dirtyPadding: false);
        HotColdSidecar? baseCold = null;
        byte[] bufA = new byte[HotLimits.MaxPackedStateBytes];
        byte[] bufB = new byte[HotLimits.MaxPackedStateBytes];

        CombatHotState a = baseState;
        int lenA = HotStatePacker.Pack(ref a, ref baseCold, bufA, canonicalize: true);
        ulong hBase = HotHash.ComputeStructuralHash(bufA.AsSpan(0, lenA), baseCold);
        Check(hBase != 0UL, "StructuralHash returned sentinel 0.");

        // 1. Zero-RNG invariance: mutating RNG streams must not alter StructuralHash.
        CombatHotState b = baseState;
        b.Rng[0].S0 ^= 0x123456789ABCDEF0UL;
        b.Rng[0].Counter += 7;
        b.Rng[3].S2 ^= 0xFEDCBA9876543210UL;
        b.NextCreatureId += 5;
        HotColdSidecar? coldB = null;
        int lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) == hBase,
            "StructuralHash leaked RNG or NextCreatureId.");

        // 2. Order-invariance on DiscardPile, Hand, ExhaustPile, and Powers.
        b = baseState;
        if (b.DiscardCount >= 2)
        {
            int d0 = b.DiscardStart;
            (b.Cards[d0], b.Cards[d0 + 1]) = (b.Cards[d0 + 1], b.Cards[d0]);
        }
        if (b.HandCount >= 2)
            (b.Cards[0], b.Cards[1]) = (b.Cards[1], b.Cards[0]);
        if (b.PowerCount >= 2)
            (b.Powers[0], b.Powers[1]) = (b.Powers[1], b.Powers[0]);
        coldB = null;
        lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) == hBase,
            "StructuralHash failed permutation invariance on Hand/Discard/Powers.");

        // 3. Order-sensitivity on DrawPile.
        b = baseState;
        if (b.DrawCount >= 2)
        {
            int dr0 = b.DrawStart;
            (b.Cards[dr0], b.Cards[dr0 + 1]) = (b.Cards[dr0 + 1], b.Cards[dr0]);
            coldB = null;
            lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
            Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) != hBase,
                "StructuralHash ignored DrawPile order.");
        }

        // 4. Semantic sensitivity: Enemy split HP, Fool arrows, Orbs, Stars, Powers, Cold DetachedCards.
        b = baseState;
        if (b.EnemyCount >= 2)
        {
            b.Enemies[0].Vital.CurrentHp -= 5;
            b.Enemies[1].Vital.CurrentHp += 5;
        }
        else if (b.EnemyCount == 1)
        {
            b.Enemies[0].Vital.Block += 5;
        }
        coldB = null;
        lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) != hBase,
            "StructuralHash ignored Enemy state.");

        b = baseState;
        b.Stars += 1;
        coldB = null;
        lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) != hBase,
            "StructuralHash ignored Stars.");

        b = baseState;
        b.Fool.MelodyCardsFinished += 1;
        coldB = null;
        lenB = HotStatePacker.Pack(ref b, ref coldB, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), coldB) != hBase,
            "StructuralHash ignored Fool state.");

        b = baseState;
        HotColdSidecar? detachedCold = new(DetachedCards: [new HotCard { CardDefId = 42 }]);
        lenB = HotStatePacker.Pack(ref b, ref detachedCold, bufB, canonicalize: true);
        Check(HotHash.ComputeStructuralHash(bufB.AsSpan(0, lenB), detachedCold) != hBase,
            "StructuralHash ignored Cold sidecar.");
    }

    private static void VerifySuffixLnsContracts()
    {
        HotAction play0 = new(HotActionKind.PlayCard, 0, -1);
        HotAction pot1 = new(HotActionKind.UsePotion, 1, -1);
        HotAction endTurn = new(HotActionKind.EndTurn, 0, -1);
        HotAction play2 = new(HotActionKind.PlayCard, 2, 0);

        HotStepTrace empty = default;
        Check(HotSuffixLns.ComputeFirstTurnPrefixSignature(in empty, out byte emptyPot) == 0UL && emptyPot == 0,
            "Empty HotStepTrace must yield zero first-turn signature.");

        HotStepTrace midTurnOnly = new([play0, play2], [[], []], firstTurnBoundaryStepCount: 0);
        Check(HotSuffixLns.ComputeFirstTurnPrefixSignature(in midTurnOnly, out _) == 0UL,
            "Mid-turn trace without EndTurn must yield zero first-turn signature.");

        HotStepTrace tA = new(
            [play0, pot1, endTurn, play2],
            [[], [new HotChoiceSelection(HotChoiceKind.HandCard, 3, 10)], [], []],
            firstTurnBoundaryStepCount: 3);
        HotStepTrace tB = new(
            [play0, pot1, endTurn, play0],
            [[], [new HotChoiceSelection(HotChoiceKind.HandCard, 3, 10)], [], []],
            firstTurnBoundaryStepCount: 3);
        HotStepTrace tC = new(
            [play0, endTurn, play2],
            [[], [], []],
            firstTurnBoundaryStepCount: 2);

        ulong sigA = HotSuffixLns.ComputeFirstTurnPrefixSignature(in tA, out byte potA);
        ulong sigB = HotSuffixLns.ComputeFirstTurnPrefixSignature(in tB, out byte potB);
        ulong sigC = HotSuffixLns.ComputeFirstTurnPrefixSignature(in tC, out byte potC);
        Check(sigA != 0UL && sigA == sigB && potA == 1 && potB == 1,
            "Identical T1 prefixes with different T2 suffixes must produce identical T1 signatures and potion counts.");
        Check(sigC != 0UL && sigC != sigA && potC == 0,
            "Distinct T1 prefixes must produce distinct T1 signatures.");

        HotStepTrace suffix = new([play2, endTurn], [[], []], firstTurnBoundaryStepCount: 2);
        HotStepTrace joined = HotStepTrace.Concat(in tA, 3, in suffix);
        Check(joined.Length == 5
            && joined.FirstTurnBoundaryStepCount == 3
            && joined.Actions[2].Kind == HotActionKind.EndTurn
            && joined.Actions[3].Kind == HotActionKind.PlayCard
            && joined.Actions[3].SlotOrHandIdx == 2
            && joined.Choices[1].Length == 1
            && joined.Choices[1][0].CardUidOrIndex == 3,
            "HotStepTrace.Concat did not preserve exact prefix + suffix actions/choices/T1 boundary.");
    }

    private static void VerifyPackedRelocation()
    {
        using HotNodeArena nodes = new();
        using PackedStateArena source = new();
        using PackedStateArena destination = new();
        HotSearchNode root = new() { ParentId = -1 };
        source.Reserve(HotLimits.MaxPackedStateBytes).Fill(0x52);
        root.StateHandle = source.CommitReserved(HotLimits.MaxPackedStateBytes);
        int rootId = nodes.AddNode(in root);
        HotSearchNode middle = new() { ParentId = rootId };
        source.Reserve(32).Fill(0x33);
        middle.StateHandle = source.CommitReserved(32);
        int middleId = nodes.AddNode(in middle);
        HotSearchNode terminal = new() { ParentId = middleId, Flags = HotNodeFlags.IsTerminal };
        int terminalId = nodes.AddNode(in terminal);
        HotSearchNode tail = new() { ParentId = middleId };
        source.Reserve(48).Fill(0x17);
        tail.StateHandle = source.CommitReserved(48);
        int tailId = nodes.AddNode(in tail);
        destination.PrepareAdditionalBytes(root.StateHandle.Length + tail.StateHandle.Length);
        Span<int> live = stackalloc int[4] { tailId, rootId, terminalId, tailId };

        long before = GC.GetAllocatedBytesForCurrentThread();
        long liveBytes = nodes.MarkPackedStates(live);
        nodes.MovePackedStates(source, destination, move: true);
        long allocation = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocation == 0, $"Packed relocation allocated {allocation} managed bytes.");
        Check(liveBytes == root.StateHandle.Length + tail.StateHandle.Length, "The packed live set counted an ID twice.");
        Check((nodes.GetRef(terminalId).Flags & HotNodeFlags.LivePackedState) == 0,
            "MarkPackedStates left LivePackedState set on an empty-handle node.");
        Check(nodes.GetRef(middleId).StateHandle == default && nodes.GetRef(tailId).ParentId == middleId,
            "Packed relocation changed an action link or retained a dropped handle.");
        Check(nodes.GetRef(rootId).StateHandle.Offset == 0
            && nodes.GetRef(tailId).StateHandle.Offset == root.StateHandle.Length
            && destination.GetSpan(nodes.GetRef(rootId).StateHandle)[0] == 0x52
            && destination.GetSpan(nodes.GetRef(tailId).StateHandle)[0] == 0x17,
            "Packed relocation changed bytes or node order.");

        // Verify _packedNodeIds grows cleanly beyond initial 16,384 capacity.
        using HotNodeArena grown = new();
        using PackedStateArena smallSource = new();
        using PackedStateArena smallDest = new();
        smallSource.Reserve(8).Fill(0x2A);
        HotStateHandle sharedHandle = smallSource.CommitReserved(8);
        const int extraCount = 16_500;
        Check(grown.TryPrepareBatch(extraCount, 0), "TryPrepareBatch failed for dynamic packed-index growth.");
        int lastId = -1;
        for (int i = 0; i < extraCount; i++)
        {
            HotSearchNode n = new() { ParentId = lastId, StateHandle = sharedHandle };
            lastId = grown.AddNode(in n);
        }
        Span<int> singleLive = stackalloc int[1] { lastId };
        long grownBytes = grown.MarkPackedStates(singleLive);
        smallDest.PrepareAdditionalBytes(grownBytes);
        grown.MovePackedStates(smallSource, smallDest, move: true);
        Check(grownBytes == 8 && grown.GetRef(lastId).StateHandle.Length == 8
            && smallDest.GetSpan(grown.GetRef(lastId).StateHandle)[0] == 0x2A,
            "Dynamic packed-index growth lost live state relocation.");
    }

    private static void VerifyTtDominance()
    {
        using PackedStateArena states = new();
        using HotTranspositionTable tt = new();
        states.Reserve(8).Fill(0x52);
        HotStateHandle handle = states.CommitReserved(8);
        HotHash128 hash = HotHash.ComputeHash(states.GetSpan(handle), null);
        HotTtQuality existing = new(100, 0, 0, 0, 0, 48, 0b0010, 0, 2, 0, 0, 2, 1, 16);
        HotTtProbeData probe = new(hash, existing);
        tt.InsertAdmitted(in probe, handle, null, states, resolvedSlot: -1);

        HotTtResult Classify(HotTtQuality candidate)
        {
            HotTtProbeData checkedProbe = new(hash, candidate);
            return tt.CheckDominance(in checkedProbe, states.GetSpan(handle), null, states, out _);
        }

        Check(Classify(existing with { ActionCount = 47, Score = 90 }) == HotTtResult.Admitted,
            "TT discarded a path with fewer total actions.");
        Check(Classify(existing with { RemainingTurnActions = 17 }) == HotTtResult.Admitted,
            "TT discarded the path with more remaining turn actions.");
        Check(Classify(existing with { ExplicitPotionProgress = 1 }) == HotTtResult.Admitted
            && Classify(existing with { ExplicitPotionProgress = 3 }) == HotTtResult.Admitted,
            "TT combined distinct explicit-potion progress.");
        Check(Classify(existing with { RemainingPotionUses = 2 }) == HotTtResult.Admitted,
            "TT discarded the path with more remaining potion uses.");
        Check(Classify(existing with { ForcedPotionMask = 0b0100 }) == HotTtResult.Admitted,
            "TT combined different forced slots.");
        Check(Classify(existing with { ActionCount = 49, ForcedPotionMask = 0 }) == HotTtResult.Dominated,
            "TT failed to prune a state dominated on action count and forced progress.");

        // Verify cross-compaction TT survival for both still-live (remapped handle) and reclaimed (hash+length+cold) nodes.
        using HotNodeArena ttNodes = new();
        using PackedStateArena arenaA = new();
        using PackedStateArena arenaB = new();
        using HotTranspositionTable ttMid = new();
        HotColdSidecar coldA = new(MonsterLogs: [new(0, [1, 2])]);
        HotColdSidecar coldB = new(MonsterLogs: [new(0, [1, 3])]);

        arenaA.Reserve(16).Fill(0x41);
        HotStateHandle hLive = arenaA.CommitReserved(16);
        HotHash128 hashLive = HotHash.ComputeHash(arenaA.GetSpan(hLive), coldA);
        int liveId = ttNodes.AddNode(new HotSearchNode { ParentId = -1, StateHandle = hLive, Hash = hashLive, Cold = coldA });
        HotTtProbeData probeLive = new(hashLive, existing);
        ttMid.InsertAdmitted(in probeLive, hLive, coldA, arenaA, resolvedSlot: -1, nodeId: liveId);

        arenaA.Reserve(24).Fill(0x7B);
        HotStateHandle hDead = arenaA.CommitReserved(24);
        HotHash128 hashDead = HotHash.ComputeHash(arenaA.GetSpan(hDead), coldA);
        int deadId = ttNodes.AddNode(new HotSearchNode { ParentId = liveId, StateHandle = hDead, Hash = hashDead, Cold = coldA });
        HotTtProbeData probeDead = new(hashDead, existing);
        ttMid.InsertAdmitted(in probeDead, hDead, coldA, arenaA, resolvedSlot: -1, nodeId: deadId);

        byte[] liveBytesCopy = arenaA.GetSpan(hLive).ToArray();
        byte[] deadBytesCopy = arenaA.GetSpan(hDead).ToArray();
        Span<int> liveOnly = stackalloc int[1] { liveId };
        long bytesToCopy = ttNodes.MarkPackedStates(liveOnly);
        arenaB.PrepareAdditionalBytes(bytesToCopy);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        ttNodes.MovePackedStates(arenaA, arenaB, move: true);
        ttMid.RelocateHandles(ttNodes);
        arenaA.Reset();
        HotTtResult liveAfter = ttMid.CheckDominance(in probeLive, liveBytesCopy, coldA, arenaB, out _);
        HotTtResult deadAfter = ttMid.CheckDominance(in probeDead, deadBytesCopy, coldA, arenaB, out _);
        HotTtResult deadColdMismatch = ttMid.CheckDominance(in probeDead, deadBytesCopy, coldB, arenaB, out _);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Check(allocAfter == 0, $"Cross-compaction TT relocation allocated {allocAfter} managed bytes.");
        Check(ttMid.ActiveEntryCount == 2, $"Expected 2 surviving TT entries across mid-turn compaction, got {ttMid.ActiveEntryCount}.");
        Check(liveAfter == HotTtResult.Dominated, "TT failed to prune still-live remapped entry after compaction.");
        Check(deadAfter == HotTtResult.DominatedFingerprintOnly, $"Expected DominatedFingerprintOnly for reclaimed TT entry, got {deadAfter}.");
        Check(ttMid.FingerprintOnlyDominatedPrunes == 1 && ttMid.DominatedPrunes == 2,
            $"Unexpected TT prune counters after compaction: exact+fp={ttMid.DominatedPrunes}, fpOnly={ttMid.FingerprintOnlyDominatedPrunes}.");
        Check(deadColdMismatch == HotTtResult.Admitted, "TT falsely matched a reclaimed entry with mismatched cold sidecar.");

        // W6 Codex P2-2: fingerprint-only post-compaction TT prunes MUST exclude IsNoVictoryExhausted certification.
        HotWaveStats exactTtOnly = new() { TranspositionPrunes = 3, FingerprintOnlyTranspositionPrunes = 0 };
        HotWaveStats fpTtPruned = new() { TranspositionPrunes = 3, FingerprintOnlyTranspositionPrunes = 1 };
        Check(HotSearchCoordinator.CanCertifyNoVictoryExhaustion(false, false, false, false, false, false,
                SearchStopReason.None, false, false, SearchBoundaryReason.None, true, in exactTtOnly)
            && !HotSearchCoordinator.CanCertifyNoVictoryExhaustion(false, false, false, false, false, false,
                SearchStopReason.None, false, false, SearchBoundaryReason.None, true, in fpTtPruned),
            "IsNoVictoryExhausted must reject passes with any fingerprint-only TT prunes.");
    }

    private static void VerifyWidenAfterPrefixMonotonicity()
    {
        SolverSearchProfile w960 = SolverSearchProfile.Wide(960, 780_000) with { MaxPileChoiceBranchesPerAction = 36 };
        HotPassOutcome combinedLimit = default(HotPassOutcome) with
        {
            StopReason = SearchStopReason.PrunedFrontierExhausted,
            Stats = new HotWaveStats { HitBeamLimit = true, HitPileChoiceLimit = true },
        };

        SolverSearchProfile? next30 = HotSearchCoordinator.WidenAfter(w960, in combinedLimit, widthCeiling: 960, victoryHasUpside: true);
        SolverSearchProfile? next60 = HotSearchCoordinator.WidenAfter(w960, in combinedLimit, widthCeiling: 1_280, victoryHasUpside: true);
        Check(next30 == next60 && next30 is { BeamWidth: 960, MaxPileChoiceBranchesPerAction: 44, MaxExpandedNodes: 780_000 },
            $"WidenAfter diverged on combined beam+pile limit: 30s={next30}, 60s={next60}");

        HotPassOutcome beamOnly = default(HotPassOutcome) with
        {
            StopReason = SearchStopReason.PostVictoryTurnLimit,
            Stats = new HotWaveStats { HitBeamLimit = true },
        };
        SolverSearchProfile? rung30 = HotSearchCoordinator.WidenAfter(next30!, in beamOnly, widthCeiling: 960, victoryHasUpside: true);
        SolverSearchProfile? rung60 = HotSearchCoordinator.WidenAfter(next60!, in beamOnly, widthCeiling: 1_280, victoryHasUpside: true);
        Check(rung30 is null && rung60 is { BeamWidth: 1_280, MaxPileChoiceBranchesPerAction: 44 },
            $"WidenAfter failed beam-rung gating after same-width retry: 30s={rung30}, 60s={rung60}");

        foreach ((int budget, int ceiling) in new[] { (5, 640), (15, 1920), (30, 1920), (60, 1920), (180, 1920), (600, 1920) })
        {
            Check(HotSearchCoordinator.PortfolioWidthCeiling(1000L * budget) == ceiling, $"Wrong {budget}s ceiling.");
            SolverSearchProfile current = SolverSearchProfile.Wide(640, 520_000);
            while (HotSearchCoordinator.WidenAfter(current, in beamOnly, ceiling, true) is { } wider)
            {
                Check(wider.BeamWidth == current.BeamWidth + 320, $"Skipped a breadth rung at {current.BeamWidth}.");
                current = wider;
            }
            Check(current.BeamWidth == ceiling, $"{budget}s ended at W{current.BeamWidth}.");
        }
        Check(HotSearchCoordinator.EarlyWidths(640) == (640, 640)
            && HotSearchCoordinator.EarlyWidths(960) == (1200, 1200), "Stage 4 early-width prefix changed.");
    }

    private static void VerifyTacticalSigAndBucketRetention()
    {
        HotCardDef[] cards = new HotCardDef[6];
        for (ushort i = 0; i < cards.Length; i++)
        {
            cards[i] = new HotCardDef
            {
                DefId = i,
                CanonicalDefId = i,
                Entry = $"TEST_CARD_{i}",
                Type = MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack,
                Rarity = MegaCrit.Sts2.Core.Entities.Cards.CardRarity.Common,
                Target = MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy,
                BaseCost = 1,
                UpgradedCost = 1,
                BaseStarCost = 0,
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
                CustomHandlerId = 0,
                OrderedVarNames = [],
                BaseVarValues = [],
                UpgradedVarValues = [],
                IsAllowedInBlitz = true,
            };
        }

        static HotPowerDef MakePowerDef(ushort id, string entry, HotPowerId pid, MegaCrit.Sts2.Core.Entities.Powers.PowerType type) => new()
        {
            DefId = id,
            Entry = entry,
            PowerId = pid,
            Type = type,
            HookMask = HotHookMask.None,
            CanHealPlayer = false,
            HasRelevantTurnStartAmount = false,
            HasRelevantSkipDurationTick = false,
            SetupWeight = 0,
            OrderedVarNames = [],
            DefaultVarValues = [],
        };

        HotPowerDef[] powers =
        [
            MakePowerDef(0, "NONE", HotPowerId.None, MegaCrit.Sts2.Core.Entities.Powers.PowerType.None),
            MakePowerDef(1, "VULNERABLE_POWER", HotPowerId.VulnerablePower, MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff),
            MakePowerDef(2, "WEAK_POWER", HotPowerId.WeakPower, MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff),
            MakePowerDef(3, "STRENGTH_POWER", HotPowerId.StrengthPower, MegaCrit.Sts2.Core.Entities.Powers.PowerType.Buff),
        ];

        HotRules rules = new()
        {
            Cards = cards,
            Powers = powers,
            Relics = [],
            Potions = [],
            Orbs = [],
            Enchantments = [],
            Afflictions = [],
            Monsters = [],
            EffectOps = [],
            MonsterMachines = [],
            ActiveRelicDefIds = [],
            ActiveRelics = [],
            StatefulRelicOrder = [],
            TrackedRelicOrder = [],
            RelicHooksByBit = [],
            RelicDefIdToStateSlot = new Dictionary<ushort, byte>(),
            StaticRelicHookMask = 0UL,
            RulesSnapshot = new HotCombatRulesSnapshot(MegaCrit.Sts2.Core.Runs.GameMode.Standard, 0, 0UL, null),
            MaxHandSize = 10,
            EncounterGoldForfeited = false,
            BaseMaxEnergy = 3,
            BaseHandDraw = 5,
            EnemySlotNames = ["E0", "E1"],
            EnemyMonsterEntries = ["M0", "M1"],
            RootPets = [],
            RootAllyOwnerSlots = [],
            CoverageManifest = new HotCoverageManifest
            {
                SupportedCardDefs = [true, true, true, true, true, true],
                SupportedPowerDefs = [true, true, true, true],
                SupportedRelicDefs = [true],
                SupportedMonsterDefs = [true, true],
                IsRootFullySupported = true,
                UnsupportedReasons = [],
            },
            CardDefIdByEntry = new Dictionary<string, ushort>(),
            PowerDefIdByEntry = new Dictionary<string, ushort>(),
            RelicDefIdByEntry = new Dictionary<string, ushort>(),
            MonsterDefIdByEntry = new Dictionary<string, ushort>(),
            VulnerablePowerDefId = 1,
            WeakPowerDefId = 2,
            StrengthPowerDefId = 3,
        };
        HotEvalLookup lookup = new(rules);
        HotSearchPolicy policy = default;

        static CombatHotState MakeTwoEnemyState(int hp0, int hp1, int blk0, int blk1)
        {
            CombatHotState s = default;
            s.RoundNumber = 1;
            s.PlayerTurnNumber = 1;
            s.Energy = 2;
            s.MaxHandSize = 10;
            s.Player.CurrentHp = 70;
            s.Player.MaxHp = 80;
            s.Player.Flags = HotCreatureFlags.Alive;
            s.EnemyCount = 2;
            s.RosterCount = 2;
            s.ActiveEnemyRoster[0] = 0;
            s.ActiveEnemyRoster[1] = 1;
            s.Enemies[0].Vital = new HotCreature { CombatId = 10, CurrentHp = hp0, MaxHp = 60, Block = blk0, Flags = HotCreatureFlags.Alive, SlotIdx = 0 };
            s.Enemies[1].Vital = new HotCreature { CombatId = 11, CurrentHp = hp1, MaxHp = 60, Block = blk1, Flags = HotCreatureFlags.Alive, SlotIdx = 1 };
            s.Enemies[0].MonsterDefId = 1;
            s.Enemies[1].MonsterDefId = 1;
            s.HandCount = 2;
            s.DrawCount = 2;
            s.DiscardCount = 2;
            s.ExhaustCount = 1;
            s.Cards[0] = new HotCard { CardDefId = 1, CardUid = 101 };
            s.Cards[1] = new HotCard { CardDefId = 2, CardUid = 102 };
            s.Cards[2] = new HotCard { CardDefId = 3, CardUid = 103 };
            s.Cards[3] = new HotCard { CardDefId = 4, CardUid = 104 };
            s.Cards[4] = new HotCard { CardDefId = 1, CardUid = 105 };
            s.Cards[5] = new HotCard { CardDefId = 5, CardUid = 106 };
            s.Cards[6] = new HotCard { CardDefId = 2, CardUid = 107 };
            return s;
        }

        // 1. Multi-enemy HP/Block/Debuff distribution must NOT collide when total EnemyHp is equal.
        CombatHotState hitEnemy0 = MakeTwoEnemyState(40, 50, 0, 0);
        CombatHotState hitEnemy1 = MakeTwoEnemyState(50, 40, 0, 0);
        HotFastSummary sum0 = HotEvaluator.ExtractStage1(in hitEnemy0, in policy);
        HotFastSummary sum1 = HotEvaluator.ExtractStage1(in hitEnemy1, in policy);
        Check(sum0.EnemyHpSum == sum1.EnemyHpSum && sum0.EnemyHpSum == 90, "Test setup expected equal EnemyHpSum.");

        HotEvaluator.EvaluateState(in hitEnemy0, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures ev0, computeStructSigs: true);
        HotEvaluator.EvaluateState(in hitEnemy1, null, rules, in policy, in lookup, in sum1, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures ev1, computeStructSigs: true);
        HotEvaluator.EvaluateState(in hitEnemy0, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evOff, computeStructSigs: false);
        Check(evOff.EnemyDistSig == 0 && evOff.DeckStructSig == 0, "Disabled computeStructSigs must leave struct signatures zero.");
        Check(ev0.EnemyDistSig != ev1.EnemyDistSig, "Multi-enemy different HP splits collided in EnemyDistSig.");

        HotSearchNode node0 = new() { EnemyHp = sum0.EnemyHpSum, PlayerHp = sum0.PlayerHp, AliveEnemyCount = 2, EnemyDistSig = ev0.EnemyDistSig, DeckStructSig = ev0.DeckStructSig };
        HotSearchNode node1 = new() { EnemyHp = sum1.EnemyHpSum, PlayerHp = sum1.PlayerHp, AliveEnemyCount = 2, EnemyDistSig = ev1.EnemyDistSig, DeckStructSig = ev1.DeckStructSig };
        ulong coarse0 = HotBeamRetention.ComputeTacticalSignature(in node0, false, false, false);
        ulong coarse1 = HotBeamRetention.ComputeTacticalSignature(in node1, false, false, false);
        ulong fine0 = HotBeamRetention.ComputeFineTacticalSignature(coarse0, in node0);
        ulong fine1 = HotBeamRetention.ComputeFineTacticalSignature(coarse1, in node1);
        Check(coarse0 == coarse1 && fine0 != fine1,
            "Multi-enemy different HP splits must share coarse umbrella sig while distinguishing fine sig.");

        CombatHotState blkEnemy0 = MakeTwoEnemyState(45, 45, 10, 0);
        CombatHotState blkEnemy1 = MakeTwoEnemyState(45, 45, 0, 10);
        HotFastSummary sumB0 = HotEvaluator.ExtractStage1(in blkEnemy0, in policy);
        HotFastSummary sumB1 = HotEvaluator.ExtractStage1(in blkEnemy1, in policy);
        HotEvaluator.EvaluateState(in blkEnemy0, null, rules, in policy, in lookup, in sumB0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evB0, computeStructSigs: true);
        HotEvaluator.EvaluateState(in blkEnemy1, null, rules, in policy, in lookup, in sumB1, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evB1, computeStructSigs: true);
        Check(evB0.EnemyDistSig != evB1.EnemyDistSig, "Multi-enemy different Block distributions collided in EnemyDistSig.");

        CombatHotState debuffEnemy0 = MakeTwoEnemyState(45, 45, 0, 0);
        debuffEnemy0.PowerCount = 1;
        debuffEnemy0.Powers[0] = new HotPower { PowerDefId = 1, OwnerSlot = 3, Amount = 2 };
        CombatHotState debuffEnemy1 = MakeTwoEnemyState(45, 45, 0, 0);
        debuffEnemy1.PowerCount = 1;
        debuffEnemy1.Powers[0] = new HotPower { PowerDefId = 1, OwnerSlot = 4, Amount = 2 };
        HotFastSummary sumD0 = HotEvaluator.ExtractStage1(in debuffEnemy0, in policy);
        HotFastSummary sumD1 = HotEvaluator.ExtractStage1(in debuffEnemy1, in policy);
        HotEvaluator.EvaluateState(in debuffEnemy0, null, rules, in policy, in lookup, in sumD0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evD0, computeStructSigs: true);
        HotEvaluator.EvaluateState(in debuffEnemy1, null, rules, in policy, in lookup, in sumD1, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evD1, computeStructSigs: true);
        Check(evD0.EnemyDistSig != evD1.EnemyDistSig, "Multi-enemy different Debuff distributions collided in EnemyDistSig.");

        // 2. DeckStructSig: DiscardPile/Hand permutation invariant, RNG invariant, pile-swap sensitive, and 0-alloc.
        CombatHotState permDiscard = hitEnemy0;
        (permDiscard.Cards[4], permDiscard.Cards[5]) = (permDiscard.Cards[5], permDiscard.Cards[4]);
        (permDiscard.Cards[0], permDiscard.Cards[1]) = (permDiscard.Cards[1], permDiscard.Cards[0]);
        permDiscard.Rng[0].S0 ^= 0xDEADBEEFCAFEBABEUL;
        permDiscard.Rng[0].Counter += 17;
        HotEvaluator.EvaluateState(in permDiscard, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evPerm, computeStructSigs: true);
        Check(evPerm.EnemyDistSig == ev0.EnemyDistSig && evPerm.DeckStructSig == ev0.DeckStructSig,
            "DiscardPile/Hand permutation or RNG change mutated EnemyDistSig/DeckStructSig.");

        CombatHotState wishSwap = hitEnemy0;
        (wishSwap.Cards[1], wishSwap.Cards[2]) = (wishSwap.Cards[2], wishSwap.Cards[1]); // Hand <-> Draw swap
        HotEvaluator.EvaluateState(in wishSwap, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evWish, computeStructSigs: true);
        Check(evWish.DeckStructSig != ev0.DeckStructSig, "Swapping cards between Hand and DrawPile collided in DeckStructSig.");

        CombatHotState exhaustSwap = hitEnemy0;
        (exhaustSwap.Cards[5], exhaustSwap.Cards[6]) = (exhaustSwap.Cards[6], exhaustSwap.Cards[5]); // Discard <-> Exhaust swap
        HotEvaluator.EvaluateState(in exhaustSwap, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evExh, computeStructSigs: true);
        Check(evExh.DeckStructSig != ev0.DeckStructSig, "Swapping cards between Discard and Exhaust collided in DeckStructSig.");

        long evalAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        HotEvaluator.EvaluateState(in hitEnemy0, null, rules, in policy, in lookup, in sum0, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evRepeat, computeStructSigs: true);
        long evalAllocDelta = GC.GetAllocatedBytesForCurrentThread() - evalAllocBefore;
        Check(evalAllocDelta == 0 && evRepeat.EnemyDistSig == ev0.EnemyDistSig && evRepeat.DeckStructSig == ev0.DeckStructSig,
            $"HotEvaluator.EvaluateState allocated {evalAllocDelta} bytes or was non-deterministic.");

        // 3. Baseline fast path (EnableEnhancedSigAndBuckets=false) vs Wave 5 two-level SigCap + Floor+Merit.
        using HotNodeArena arena = new();
        using HotBeamRetention retention = new(512);
        Span<int> allIds = stackalloc int[120];
        for (int i = 0; i < 60; i++)
        {
            int enemyHp = i < 12 ? 90 : (91 + i);
            uint enemySig = i < 3 ? 0x11111111u : i < 6 ? 0x22222222u : i < 9 ? 0x33333333u : i < 12 ? 0x44444444u : (uint)(0x50000000 + i);
            uint deckSig = i < 12 ? 0x99999999u : (uint)(0x60000000 + i);
            HotSearchNode n = new()
            {
                Hash = new HotHash128((ulong)(i + 1), 1UL),
                Score = 1_000_000L - i * 1_000L,
                PlayerHp = 70,
                EnemyHp = enemyHp,
                AliveEnemyCount = 2,
                ExplicitPotionCount = 0,
                PotionCount = 0,
                EnemyDistSig = enemySig,
                DeckStructSig = deckSig,
            };
            allIds[i] = arena.AddNode(in n);
        }
        for (int i = 0; i < 30; i++)
        {
            HotSearchNode n = new()
            {
                Hash = new HotHash128((ulong)(100 + i), 2UL),
                Score = 200_000L - i * 1_000L,
                PlayerHp = 70,
                EnemyHp = 90 + i,
                AliveEnemyCount = 2,
                ExplicitPotionCount = 1,
                PotionCount = 1,
                PotionMask = 1,
                EnemyDistSig = 0xBBBBBBBBu,
                DeckStructSig = (uint)(0x30000000 + i),
            };
            allIds[60 + i] = arena.AddNode(in n);
        }
        for (int i = 0; i < 30; i++)
        {
            HotSearchNode n = new()
            {
                Hash = new HotHash128((ulong)(200 + i), 3UL),
                Score = 100_000L - i * 1_000L,
                PlayerHp = 70,
                EnemyHp = 90 + i,
                AliveEnemyCount = 2,
                ExplicitPotionCount = 2,
                PotionCount = 2,
                PotionMask = 3,
                EnemyDistSig = 0xCCCCCCCCu,
                DeckStructSig = (uint)(0x40000000 + i),
            };
            allIds[90 + i] = arena.AddNode(in n);
        }

        Span<int> baseOut = stackalloc int[64];
        Span<int> shortlistOut = stackalloc int[64];
        Span<int> finalOut = stackalloc int[64];
        Span<int> earlyOut = stackalloc int[64];

        retention.EnableEnhancedSigAndBuckets = false;
        _ = retention.PruneLayer(allIds, arena, 64, baseOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: false);
        retention.EnableEnhancedSigAndBuckets = true;
        _ = retention.PruneLayer(allIds, arena, 64, shortlistOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: true);
        _ = retention.PruneLayer(allIds, arena, 64, finalOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: false);
        _ = retention.PruneLayer(allIds, arena, 64, earlyOut, in policy, isTurnBoundary: false, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 0, isPreRolloutShortlist: false);

        long pruneAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        retention.EnableEnhancedSigAndBuckets = false;
        int baseKept = retention.PruneLayer(allIds, arena, 64, baseOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: false);
        retention.EnableEnhancedSigAndBuckets = true;
        int shortlistKept = retention.PruneLayer(allIds, arena, 64, shortlistOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: true);
        int finalKept = retention.PruneLayer(allIds, arena, 64, finalOut, in policy, isTurnBoundary: true, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 2, isPreRolloutShortlist: false);
        int earlyKept = retention.PruneLayer(allIds, arena, 64, earlyOut, in policy, isTurnBoundary: false, preferPotionBuckets: true, useRolloutScores: false, turnLayer: 0, isPreRolloutShortlist: false);
        long pruneAllocDelta = GC.GetAllocatedBytesForCurrentThread() - pruneAllocBefore;
        Check(pruneAllocDelta == 0, $"HotBeamRetention.PruneLayer allocated {pruneAllocDelta} managed bytes.");
        Check(baseKept == 64 && shortlistKept == 64 && finalKept == 64 && earlyKept == 64,
            $"Expected 64 survivors, got base={baseKept}, shortlist={shortlistKept}, final={finalKept}, early={earlyKept}.");

        int baseBkt0 = 0, baseCoarse = 0;
        for (int i = 0; i < baseKept; i++)
        {
            ref readonly HotSearchNode n = ref arena.GetRef(baseOut[i]);
            if (n.ExplicitPotionCount == 0)
            {
                baseBkt0++;
                if (n.EnemyHp == 90) baseCoarse++;
            }
        }
        Check(baseBkt0 == 17 && baseCoarse == 2, $"Baseline fast-path mismatch: bkt0={baseBkt0}, coarse={baseCoarse}.");

        int shortlistCoarse = 0, shortlistFineA = 0, shortlistFineB = 0, shortlistFineC = 0, shortlistFineD = 0;
        for (int i = 0; i < shortlistKept; i++)
        {
            ref readonly HotSearchNode n = ref arena.GetRef(shortlistOut[i]);
            if (n.ExplicitPotionCount == 0 && n.EnemyHp == 90)
            {
                shortlistCoarse++;
                if (n.EnemyDistSig == 0x11111111u) shortlistFineA++;
                else if (n.EnemyDistSig == 0x22222222u) shortlistFineB++;
                else if (n.EnemyDistSig == 0x33333333u) shortlistFineC++;
                else if (n.EnemyDistSig == 0x44444444u) shortlistFineD++;
            }
        }
        Check(shortlistCoarse == 8 && shortlistFineA == 2 && shortlistFineB == 2 && shortlistFineC == 2 && shortlistFineD == 2,
            $"Shortlist two-level cap mismatch: coarse={shortlistCoarse}, A={shortlistFineA}, B={shortlistFineB}, C={shortlistFineC}, D={shortlistFineD}.");

        int finalCoarse = 0, finalFineA = 0, finalFineB = 0;
        int bkt0T3 = 0, bkt1T3 = 0, bkt2T3 = 0;
        for (int i = 0; i < finalKept; i++)
        {
            ref readonly HotSearchNode n = ref arena.GetRef(finalOut[i]);
            if (n.ExplicitPotionCount == 0)
            {
                bkt0T3++;
                if (n.EnemyHp == 90)
                {
                    finalCoarse++;
                    if (n.EnemyDistSig == 0x11111111u) finalFineA++;
                    else if (n.EnemyDistSig == 0x22222222u) finalFineB++;
                }
            }
            else if (n.ExplicitPotionCount == 1) bkt1T3++;
            else bkt2T3++;
        }
        Check(finalCoarse == 3 && finalFineA == 2 && finalFineB == 1,
            $"Final boundary two-level cap mismatch: coarse={finalCoarse}, A={finalFineA}, B={finalFineB}.");
        Check(bkt0T3 >= 28, $"T3+ Floor+Merit failed to expand dominant bkt0 beyond rigid 26% cap: bkt0={bkt0T3}/64.");
        Check(bkt1T3 >= 14 && bkt2T3 >= 10, $"T3+ Floor+Merit failed to protect 65% potion floors: bkt1={bkt1T3}, bkt2={bkt2T3}.");

        int bkt0T1 = 0, bkt1T1 = 0, bkt2T1 = 0, midCoarse = 0, midFineA = 0, midFineB = 0, midFineC = 0;
        for (int i = 0; i < earlyKept; i++)
        {
            ref readonly HotSearchNode n = ref arena.GetRef(earlyOut[i]);
            if (n.ExplicitPotionCount == 0)
            {
                bkt0T1++;
                if (n.EnemyHp == 90)
                {
                    midCoarse++;
                    if (n.EnemyDistSig == 0x11111111u) midFineA++;
                    else if (n.EnemyDistSig == 0x22222222u) midFineB++;
                    else if (n.EnemyDistSig == 0x33333333u) midFineC++;
                }
            }
            else if (n.ExplicitPotionCount == 1) bkt1T1++;
            else bkt2T1++;
        }
        Check(midCoarse == 6 && midFineA == 2 && midFineB == 2 && midFineC == 2,
            $"MidTurn two-level cap mismatch: coarse={midCoarse}, A={midFineA}, B={midFineB}, C={midFineC}.");
        Check(bkt0T1 == 20 && bkt1T1 > bkt2T1 && bkt2T1 >= 15,
            $"T1 paid-only merit mismatch: bkt0={bkt0T1}, bkt1={bkt1T1}, bkt2={bkt2T1}.");
    }

    private static void VerifyStagedRelocation(CombatRootSnapshot root, BattleDamageSnapshot damage, SearchPolicySnapshot snapshot)
    {
        HotRootBundle bundle = root.HotRoot;
        CombatHotState state = bundle.RootState;
        short[] costs = HotPotionPolicy.BuildRootSlotCosts(root, in state, bundle.Rules);
        HotSearchPolicy policy = new(root, damage, snapshot, bundle.Rules, in state, costs);
        HotEvalLookup lookup = new(bundle.Rules);
        using HotParallelExpander expander = new(4);
        using HotNodeArena nodes = new();
        using HotTranspositionTable tt = new();
        using PackedStateArena source = new();
        using PackedStateArena destination = new();
        PackedStateArena main = source, compact = destination;
        main.Reserve(37).Fill(0x55);
        main.CommitReserved(37);
        HotColdSidecar? cold = new(MonsterLogs: [new(0, [1, 2])]);
        Span<int> parents = stackalloc int[8];
        for (int i = 0; i < parents.Length; i++)
        {
            state.Gold++;
            int length = HotStatePacker.ComputePackedSize(in state);
            int written = HotStatePacker.Pack(ref state, ref cold, main.Reserve(length), canonicalize: true);
            HotStateHandle handle = main.CommitReserved(written);
            parents[i] = nodes.AddNode(new HotSearchNode { ParentId = -1, StateHandle = handle,
                Hash = HotHash.ComputeHash(main.GetSpan(handle), cold), Cold = cold, Turn = (byte)state.PlayerTurnNumber });
        }
        HotWaveStats stats = default;
        int peakTt = 0, peakCache = 0, fallback = -1;
        bool hasFallback = false;
        HotRouteKey key = default;
        List<int> step = new(3), turn = new(4), victories = new(3);
        expander.RunStandPatBatch(parents[..1], nodes, main, bundle.Rules, in policy, in lookup, HotEvalMode.Balanced,
            turn, victories, ref fallback, ref key, ref hasFallback, ref stats, CancellationToken.None, 0, tt);
        Check(turn.Count == 1 && tt.ActiveEntryCount == 1 && expander.StandPatCacheCount == 1, "Expected a cached stand-pat.");
        HotWaveExpansionConfig config = new(false, false, false, 0, 0, 16, 16, endTurnOnly: true);
        var batch = expander.StageWave(parents[..3], nodes, main, bundle.Rules, in policy, in lookup,
            costs, in config, HotIncumbentBound.None, ref stats, CancellationToken.None);
        long full = main.TotalCommittedBytes + batch.Bytes;
        Check(batch.Nodes == 3 && batch.Bytes > 0 && stats.PeakBatchStagedBytes == batch.Bytes
            && !HotSearchCoordinator.ExceedsPackedBudget(main, batch.Bytes, full)
            && HotSearchCoordinator.ExceedsPackedBudget(main, batch.Bytes, full - 1), "Exact staged-byte admission failed.");

        int completed = turn[0];
        turn.Clear();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        bool moved = HotSearchCoordinator.CompactPackedStates(nodes, ref main, ref compact, tt, expander, ref stats,
            ref peakTt, ref peakCache, parents[..4], [completed], parents[4..5], parents[5..6], parents[6], parents[7..],
            skipWithoutReclaim: true);
        expander.CommitWave(batch, main, tt, true, step, turn, victories, ref fallback, ref key, ref hasFallback, ref stats);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Check(moved && main == destination && source.TotalCommittedBytes == 0 && turn.Count == 3
            && peakTt == 1 && peakCache == 1 && tt.ActiveEntryCount == 0 && expander.StandPatCacheCount == 0
            && stats.CompactionBytesReclaimed == 40 && main.TotalCommittedBytes == full - 40
            && main.TotalCommittedBytes == stats.CompactionLiveBytesCopied + batch.Bytes, "Staged batch lost across arena swap.");
        foreach (int id in parents)
            Check(HotHash.ComputeHash(main.GetSpan(nodes.GetRef(id).StateHandle), nodes.GetRef(id).Cold) == nodes.GetRef(id).Hash,
                "Relocation lost a live parent.");
        Check(nodes.GetRef(completed).Hash == nodes.GetRef(turn[0]).Hash, "Stand-pat completion changed across relocation.");
        for (int i = 0; i < turn.Count; i++)
        {
            ref readonly HotSearchNode child = ref nodes.GetRef(turn[i]);
            Check(child.ParentId == parents[i] && child.Cold?.MonsterLogs is { Length: 1 }
                && HotHash.ComputeHash(main.GetSpan(child.StateHandle), child.Cold) == child.Hash,
                "Ordered commit changed staged state bytes, sidecar, or parent.");
        }
        Check(allocated == 0, $"Staged relocation and ordered commit allocated {allocated} coordinator bytes.");
        Console.WriteLine($"[PASS] Staged relocation: {batch.Nodes} parents, {batch.Bytes} aligned bytes, {allocated} B coordinator allocation.");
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
        s.Fool.MelodyResets = 1;
        if (dirtyPadding)
        {
            s.Fool.Arrows[10] = 0xFFFF;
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
        // Offset 984 + 71 is HotFoolState.MelodyResets (active non-padding field).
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

    private static HotCardDef MakeSyntheticCardDef(
        ushort defId,
        string entry,
        CardType type,
        TargetType target,
        sbyte baseCost,
        short baseDamage = 0,
        short upgradedDamage = 0,
        HotCustomCardId cardId = HotCustomCardId.None,
        HotCardDomain domain = HotCardDomain.None)
    {
        return new HotCardDef
        {
            DefId = defId,
            CanonicalDefId = defId,
            CardId = cardId,
            CustomCardId = cardId,
            Domain = domain,
            Entry = entry,
            Type = type,
            Target = target,
            BaseCost = baseCost,
            UpgradedCost = baseCost,
            BaseStarCost = -1,
            BaseKeywords = 0,
            BaseDamage = baseDamage,
            UpgradedDamage = upgradedDamage != 0 ? upgradedDamage : baseDamage,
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
            CustomHandlerId = (ushort)cardId,
            OrderedVarNames = [],
            BaseVarValues = [],
            UpgradedVarValues = [],
            IsAllowedInBlitz = true,
        };
    }

    private static HotPowerDef MakeSyntheticPowerDef(
        ushort defId,
        HotPowerId powerId,
        HotPowerDomain domain,
        string entry,
        PowerType type,
        HotHookMask hookMask)
    {
        return new HotPowerDef
        {
            DefId = defId,
            PowerId = powerId,
            Domain = domain,
            Entry = entry,
            Type = type,
            HookMask = hookMask,
            CanHealPlayer = false,
            HasRelevantTurnStartAmount = false,
            HasRelevantSkipDurationTick = false,
            SetupWeight = 0,
            OrderedVarNames = [],
            DefaultVarValues = [],
            StackType = PowerStackType.Counter,
        };
    }

    private static HotRules BuildSyntheticCombatRules(
        HotCardDef[] cards,
        HotPowerDef[] powers,
        byte maxHandSize = 10,
        bool hasPaperFrog = false,
        bool hasPaperKraneRelic = false,
        HotMonsterDef[]? monsters = null,
        HotMonsterMachine[]? machines = null)
    {
        int maxCardEnum = Enum.GetValues<HotCustomCardId>().Max(static x => (int)x);
        ushort[] cardDefIdByCardId = new ushort[maxCardEnum + 1];
        Dictionary<string, ushort> cardByEntry = new(StringComparer.Ordinal);
        for (int i = 1; i < cards.Length; i++)
        {
            HotCardDef c = cards[i];
            if (c.CardId != HotCustomCardId.None)
                cardDefIdByCardId[(int)c.CardId] = c.DefId;
            cardByEntry[c.Entry] = c.DefId;
        }

        int maxPowerEnum = Enum.GetValues<HotPowerId>().Max(static x => (int)x);
        ushort[] powerDefIdByPowerId = new ushort[maxPowerEnum + 1];
        Dictionary<string, ushort> powerByEntry = new(StringComparer.Ordinal);
        for (int i = 1; i < powers.Length; i++)
        {
            HotPowerDef p = powers[i];
            if (p.PowerId != HotPowerId.None)
                powerDefIdByPowerId[(int)p.PowerId] = p.DefId;
            powerByEntry[p.Entry] = p.DefId;
        }

        HotMonsterDef[] resolvedMonsters = monsters ?? [null!];
        Dictionary<string, ushort> monsterByEntry = new(StringComparer.Ordinal);
        bool[] supportedMonsters = new bool[resolvedMonsters.Length];
        supportedMonsters[0] = true;
        for (int i = 1; i < resolvedMonsters.Length; i++)
        {
            monsterByEntry[resolvedMonsters[i].Entry] = resolvedMonsters[i].DefId;
            supportedMonsters[i] = true;
        }

        byte[][] relicHooksByBit = new byte[64][];
        for (int b = 0; b < 64; b++)
            relicHooksByBit[b] = [];

        return new HotRules
        {
            Cards = cards,
            Powers = powers,
            Relics = [null!],
            Potions = [null!],
            Orbs = [null!],
            Enchantments = [null!],
            Afflictions = [null!],
            Monsters = resolvedMonsters,
            EffectOps = [],
            MonsterMachines = machines ?? [],
            CardDefIdByCardId = cardDefIdByCardId,
            PowerDefIdByPowerId = powerDefIdByPowerId,
            ActiveRelicDefIds = [],
            ActiveRelics = [],
            StatefulRelicOrder = [],
            TrackedRelicOrder = [],
            RelicHooksByBit = relicHooksByBit,
            RelicDefIdToStateSlot = new Dictionary<ushort, byte>(),
            StaticRelicHookMask = 0,
            RulesSnapshot = new HotCombatRulesSnapshot(GameMode.Standard, 0, 0, null),
            MaxHandSize = maxHandSize,
            EncounterGoldForfeited = false,
            BaseMaxEnergy = 3,
            BaseHandDraw = 5,
            EnemySlotNames = ["E0"],
            EnemyMonsterEntries = ["SYNTHETIC_ENEMY"],
            RootPets = [],
            RootAllyOwnerSlots = [],
            CoverageManifest = new HotCoverageManifest
            {
                SupportedCardDefs = new bool[cards.Length],
                SupportedPowerDefs = new bool[powers.Length],
                SupportedRelicDefs = [true],
                SupportedMonsterDefs = supportedMonsters,
                IsRootFullySupported = true,
                UnsupportedReasons = [],
            },
            CardDefIdByEntry = cardByEntry,
            PowerDefIdByEntry = powerByEntry,
            RelicDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal),
            MonsterDefIdByEntry = monsterByEntry,
            VulnerablePowerDefId = powerDefIdByPowerId[(int)HotPowerId.VulnerablePower],
            WeakPowerDefId = powerDefIdByPowerId[(int)HotPowerId.WeakPower],
            StrengthPowerDefId = powerDefIdByPowerId[(int)HotPowerId.StrengthPower],
            ThornsPowerDefId = powerDefIdByPowerId[(int)HotPowerId.ThornsPower],
            HasPaperFrog = hasPaperFrog,
            HasPaperKraneRelic = hasPaperKraneRelic,
        };
    }

    private static CombatHotState CreateSyntheticPlayerTurnState(int enemyHp, int enemyBlock = 0, byte maxHandSize = 10)
    {
        CombatHotState s = default;
        s.CombatFlags = HotCombatFlags.IsInProgress;
        s.CurrentSide = HotCombatSide.Player;
        s.PlayerPhase = (byte)PlayerTurnPhase.Play;
        s.RoundNumber = 1;
        s.Energy = 5;
        s.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 5;
        s.MaxHandSize = maxHandSize;
        s.NextCardUid = 100;
        s.Player = new HotCreature
        {
            CurrentHp = 80,
            MaxHp = 80,
            Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
        };
        s.EnemyCount = 1;
        s.RosterCount = 1;
        s.ActiveEnemyRoster[0] = 0;
        s.Enemies[0] = new HotEnemy
        {
            Vital = new HotCreature
            {
                CurrentHp = enemyHp,
                MaxHp = Math.Max(enemyHp, 100),
                Block = enemyBlock,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
            },
        };
        return s;
    }

    private static void VerifyAllForOneFullHandDiscardOrder()
    {
        // Card defs:
        // 1 = ALL_FOR_ONE (2-cost Attack, 10 dmg)
        // 2 = FILLER_SKILL (1-cost Skill)
        // 3 = ZERO_ATK (0-cost Attack)
        // 4 = ZERO_SKILL (0-cost Skill)
        // 5 = ONE_ATK (1-cost Attack, may be cost-modified to 0)
        // 6 = ZERO_STATUS (0-cost Status - must be skipped by AllForOne filter)
        // 7 = X_ATK (CostsX Attack - must be skipped by AllForOne filter)
        HotCardDef[] cards =
        [
            null!,
            MakeSyntheticCardDef(1, "ALL_FOR_ONE", CardType.Attack, TargetType.AnyEnemy, 2, baseDamage: 10, upgradedDamage: 14, cardId: HotCustomCardId.AllForOne, domain: HotCardDomain.Defect),
            MakeSyntheticCardDef(2, "FILLER_SKILL", CardType.Skill, TargetType.Self, 1),
            MakeSyntheticCardDef(3, "ZERO_ATK", CardType.Attack, TargetType.AnyEnemy, 0),
            MakeSyntheticCardDef(4, "ZERO_SKILL", CardType.Skill, TargetType.Self, 0),
            MakeSyntheticCardDef(5, "ONE_ATK", CardType.Attack, TargetType.AnyEnemy, 1),
            MakeSyntheticCardDef(6, "ZERO_STATUS", CardType.Status, TargetType.None, 0),
            MakeSyntheticCardDef(7, "X_ATK", CardType.Attack, TargetType.AnyEnemy, 0),
        ];
        HotRules rules = BuildSyntheticCombatRules(cards, [null!], maxHandSize: 10);
        HotExecScratch scratch = new();

        // Case A: Hand starts at 10 (AllForOne + 9 fillers). Moving AllForOne to Play leaves 9 in Hand (1 slot free).
        // Discard: [Z1(11), N1(12), Z2(13), S0(14), X0(15), Z3_mod0(16), N2(17)]
        // Vanilla AllForOne snapshots [11, 13, 16]:
        //   11 -> Hand (now 10/10)
        //   13 -> Hand full -> moved to Discard bottom
        //   16 -> Hand full -> moved to Discard bottom (after 13)
        //   AllForOne(1) finishes play -> moved to Discard bottom (after 16)
        // Expected Discard: [12, 14, 15, 17, 13, 16, 1]
        CombatHotState BuildCaseA()
        {
            CombatHotState st = CreateSyntheticPlayerTurnState(enemyHp: 100, maxHandSize: 10);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, st.HandCount);
            for (ushort u = 2; u <= 10; u++)
                HotPiles.AddCard(ref st, new HotCard { CardDefId = 2, CardUid = u, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, st.HandCount);

            HotPiles.AddCard(ref st, new HotCard { CardDefId = 3, CardUid = 11, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Discard, st.DiscardCount);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 5, CardUid = 12, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Discard, st.DiscardCount);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 4, CardUid = 13, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Discard, st.DiscardCount);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 6, CardUid = 14, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Discard, st.DiscardCount);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 7, CardUid = 15, BaseEnergyCost = 0, BaseStarCost = -1, Flags = HotCardFlags.CostsX }, HotPileKind.Discard, st.DiscardCount);
            HotCard modZero = new() { CardDefId = 5, CardUid = 16, BaseEnergyCost = 1, BaseStarCost = -1 };
            HotColdSidecar? tmpCold = null;
            HotCostModifiers.AddEnergyModifier(ref modZero, ref tmpCold, 0, isAbsolute: true, (int)LocalCostModifierExpiration.EndOfCombat, false);
            HotPiles.AddCard(ref st, in modZero, HotPileKind.Discard, st.DiscardCount);
            HotPiles.AddCard(ref st, new HotCard { CardDefId = 5, CardUid = 17, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Discard, st.DiscardCount);
            return st;
        }

        // Warmup + zero-alloc check
        CombatHotState warmA = BuildCaseA();
        HotColdSidecar? warmCold = null;
        _ = HotCombatEngine.Step(ref warmA, ref warmCold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));

        CombatHotState sA = BuildCaseA();
        HotColdSidecar? coldA = null;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        HotStepResult resA = HotCombatEngine.Step(ref sA, ref coldA, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Check(resA.Executed && !resA.NeedsChoice, "AllForOne Case A did not execute cleanly.");
        Check(allocAfter - allocBefore == 0, $"AllForOne Case A allocated {allocAfter - allocBefore} bytes (expected 0).");
        Check(sA.Enemies[0].Vital.CurrentHp == 90, $"AllForOne Case A enemy HP expected 90, got {sA.Enemies[0].Vital.CurrentHp}.");
        Check(sA.HandCount == 10 && sA.Cards[9].CardUid == 11,
            $"AllForOne Case A expected HandCount=10 with uid=11 at end, got HandCount={sA.HandCount}, lastUid={(sA.HandCount > 0 ? sA.Cards[sA.HandCount - 1].CardUid : 0)}.");

        ushort[] expectedDiscardA = [12, 14, 15, 17, 13, 16, 1];
        Check(sA.DiscardCount == expectedDiscardA.Length,
            $"AllForOne Case A expected DiscardCount={expectedDiscardA.Length}, got {sA.DiscardCount}.");
        for (int i = 0; i < expectedDiscardA.Length; i++)
        {
            ushort gotUid = sA.Cards[sA.DiscardStart + i].CardUid;
            Check(gotUid == expectedDiscardA[i],
                $"AllForOne Case A discard[{i}] mismatch: expected uid={expectedDiscardA[i]}, got uid={gotUid}.");
        }

        // Case B: Hand is already at MaxHandSize even after AllForOne moves to Play (3 cards in hand with MaxHandSize=2).
        // Discard: [Z1(21), N1(22), N2(23), Z2(24)] -> Expected Discard: [22, 23, 21, 24, 1]
        HotRules rulesB = BuildSyntheticCombatRules(cards, [null!], maxHandSize: 2);
        CombatHotState sB = CreateSyntheticPlayerTurnState(enemyHp: 100, maxHandSize: 2);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, sB.HandCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, sB.HandCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 2, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, sB.HandCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 3, CardUid = 21, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Discard, sB.DiscardCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 5, CardUid = 22, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Discard, sB.DiscardCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 5, CardUid = 23, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Discard, sB.DiscardCount);
        HotPiles.AddCard(ref sB, new HotCard { CardDefId = 4, CardUid = 24, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Discard, sB.DiscardCount);

        HotColdSidecar? coldB = null;
        HotStepResult resB = HotCombatEngine.Step(ref sB, ref coldB, rulesB, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
        Check(resB.Executed && !resB.NeedsChoice, "AllForOne Case B did not execute cleanly.");
        Check(sB.HandCount == 2 && sB.Cards[0].CardUid == 2 && sB.Cards[1].CardUid == 3,
            $"AllForOne Case B hand mutated unexpectedly (HandCount={sB.HandCount}).");
        ushort[] expectedDiscardB = [22, 23, 21, 24, 1];
        Check(sB.DiscardCount == expectedDiscardB.Length,
            $"AllForOne Case B expected DiscardCount={expectedDiscardB.Length}, got {sB.DiscardCount}.");
        for (int i = 0; i < expectedDiscardB.Length; i++)
        {
            ushort gotUid = sB.Cards[sB.DiscardStart + i].CardUid;
            Check(gotUid == expectedDiscardB[i],
                $"AllForOne Case B discard[{i}] mismatch: expected uid={expectedDiscardB[i]}, got uid={gotUid}.");
        }
    }

    private static void VerifyBlightStrikeTotalDamageAndNesting()
    {
        HotCardDef[] cards =
        [
            null!,
            MakeSyntheticCardDef(1, "BLIGHT_STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, baseDamage: 8, upgradedDamage: 10, cardId: HotCustomCardId.BlightStrike, domain: HotCardDomain.Necrobinder),
        ];
        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.DoomPower, HotPowerDomain.Necrobinder, "DOOM_POWER", PowerType.Debuff, HotHookMask.BeforeTurnEnd | HotHookMask.AfterTurnEnd),
            MakeSyntheticPowerDef(2, HotPowerId.ReaperFormPower, HotPowerDomain.Necrobinder, "REAPER_FORM_POWER", PowerType.Buff, HotHookMask.AfterDamageGiven),
            MakeSyntheticPowerDef(3, HotPowerId.SleightOfFleshPower, HotPowerDomain.Necrobinder, "SLEIGHT_OF_FLESH_POWER", PowerType.Buff, HotHookMask.AfterPowerAmountChanged),
            MakeSyntheticPowerDef(4, HotPowerId.BufferPower, HotPowerDomain.Core, "BUFFER_POWER", PowerType.Buff, HotHookMask.ModifyDamageCap),
        ];
        HotRules rules = BuildSyntheticCombatRules(cards, powers);
        HotExecScratch scratch = new();

        // Case 1 (#34 exact repro): ReaperForm(1) + SleightOfFlesh(13), enemy HP=302, Block=0, Doom=37.
        // Play BlightStrike+1 (10 dmg):
        //   Attack deals 10 (HP 302->292) -> ReaperForm applies +10 Doom (37->47) -> SleightOfFlesh deals 13 (HP 292->279)
        //   BlightStrike must read TotalDamage=10 (NOT 23) -> applies +10 Doom (47->57) -> SleightOfFlesh deals 13 (HP 279->266).
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp: 302, enemyBlock: 0);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.ReaperFormPower, 1);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.SleightOfFleshPower, 13);
            HotCombatEngine.SetPowerAmount(ref s, rules, 3, rules.GetPowerDefId(HotPowerId.DoomPower), 37);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

            HotStepResult res = HotCombatEngine.Step(ref s, ref cold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
            int doom = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.DoomPower);
            Check(res.Executed && !res.NeedsChoice, "BlightStrike Case 1 did not execute cleanly.");
            Check(HotCombatEngine.t_lastAttackTotalDamage == 10,
                $"BlightStrike Case 1 expected t_lastAttackTotalDamage=10, got {HotCombatEngine.t_lastAttackTotalDamage}.");
            Check(doom == 57, $"BlightStrike Case 1 expected Doom=57 (not 70), got {doom}.");
            Check(s.Enemies[0].Vital.CurrentHp == 266,
                $"BlightStrike Case 1 expected enemy HP=266, got {s.Enemies[0].Vital.CurrentHp}.");
        }

        // Case 2a: Partial Block (Block=4, HP=100, BlightStrike+1 = 10 dmg) -> 4 blocked + 6 unblocked = 10 TotalDamage -> Doom=10.
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp: 100, enemyBlock: 4);
            HotColdSidecar? cold = null;
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

            HotStepResult res = HotCombatEngine.Step(ref s, ref cold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
            int doom = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.DoomPower);
            Check(res.Executed && !res.NeedsChoice, "BlightStrike Case 2a failed.");
            Check(HotCombatEngine.t_lastAttackTotalDamage == 10 && doom == 10 && s.Enemies[0].Vital.Block == 0 && s.Enemies[0].Vital.CurrentHp == 94,
                $"BlightStrike Case 2a mismatch: total={HotCombatEngine.t_lastAttackTotalDamage}, doom={doom}, blk={s.Enemies[0].Vital.Block}, hp={s.Enemies[0].Vital.CurrentHp}.");
        }

        // Case 2b: Full Block (Block=15, HP=100, BlightStrike+1 = 10 dmg) -> 10 blocked + 0 unblocked = 10 TotalDamage -> Doom=10.
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp: 100, enemyBlock: 15);
            HotColdSidecar? cold = null;
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

            HotStepResult res = HotCombatEngine.Step(ref s, ref cold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
            int doom = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.DoomPower);
            Check(res.Executed && !res.NeedsChoice, "BlightStrike Case 2b failed.");
            Check(HotCombatEngine.t_lastAttackTotalDamage == 10 && doom == 10 && s.Enemies[0].Vital.Block == 5 && s.Enemies[0].Vital.CurrentHp == 100,
                $"BlightStrike Case 2b mismatch: total={HotCombatEngine.t_lastAttackTotalDamage}, doom={doom}, blk={s.Enemies[0].Vital.Block}, hp={s.Enemies[0].Vital.CurrentHp}.");
        }

        // Case 3: Block=4 + BufferPower=1 (HP=100, BlightStrike+1 = 10 dmg) -> 4 blocked + 0 unblocked (Buffer blocks 6) = 4 TotalDamage -> Doom=4.
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp: 100, enemyBlock: 4);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 3, 3, HotPowerId.BufferPower, 1);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

            HotStepResult res = HotCombatEngine.Step(ref s, ref cold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0));
            int doom = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.DoomPower);
            int buffer = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.BufferPower);
            Check(res.Executed && !res.NeedsChoice, "BlightStrike Case 3 failed.");
            Check(HotCombatEngine.t_lastAttackTotalDamage == 4 && doom == 4 && buffer == 0 && s.Enemies[0].Vital.Block == 0 && s.Enemies[0].Vital.CurrentHp == 100,
                $"BlightStrike Case 3 mismatch: total={HotCombatEngine.t_lastAttackTotalDamage}, doom={doom}, buffer={buffer}, blk={s.Enemies[0].Vital.Block}, hp={s.Enemies[0].Vital.CurrentHp}.");
        }

        // Case 4: Multi-hit attack (2x10 dmg) against Block=6 + ReaperForm(1) + SleightOfFlesh(13) -> nested damage on each hit must not leak.
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp: 200, enemyBlock: 6);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.ReaperFormPower, 1);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.SleightOfFleshPower, 13);

            HotCombatEngine.ExecuteDealerSingleTargetAttack(
                ref s, ref cold, rules, scratch,
                dealerSlot: 0, cardIdx: -1, cardDefId: 1,
                targetEnemySlot: 0, baseDamage: 10, hits: 2, powered: true);

            int doom = HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.DoomPower);
            Check(HotCombatEngine.t_lastAttackTotalDamage == 20 && HotCombatEngine.t_lastAttackUnblockedDamage == 14,
                $"Multi-hit nested attack mismatch: total={HotCombatEngine.t_lastAttackTotalDamage}, unblocked={HotCombatEngine.t_lastAttackUnblockedDamage}.");
            Check(doom == 20 && s.Enemies[0].Vital.CurrentHp == 160,
                $"Multi-hit nested attack state mismatch: doom={doom}, hp={s.Enemies[0].Vital.CurrentHp}.");
        }
    }

    private static void VerifyLowerBoundAndEarlyStopArchitecture()
    {
        static HotRouteKey MakeCleanWinKey(
            int netHpDeltaCenti,
            int netPotionCostCenti,
            byte optionalPaidCount = 0,
            int projectedBattleHpLost = 0,
            int projectedBattlePotions = 0,
            int endTurn = 2,
            bool allGrowthSatisfied = true,
            bool allRelicSatisfied = true,
            int outstandingStolen = 0,
            bool forfeitsGold = false,
            byte deathSaveCount = 0,
            ushort potionMask = 0,
            short relicHpCredit = 0,
            ushort relicSatisfiedPriority = 0,
            int growthHpCredit = 0,
            int growthRewardCount = 0)
        {
            return new HotRouteKey(
                Won: true,
                Survives: true,
                DeathSaveUseCount: deathSaveCount,
                OutstandingStolen: outstandingStolen,
                ForfeitsGold: forfeitsGold,
                StrategicHpDeficit: -netHpDeltaCenti / HotSearchConstants.HpFixedScale,
                OptionalPotionStrategicCost: netPotionCostCenti / HotSearchConstants.HpFixedScale,
                RawPotionStrategicCost: netPotionCostCenti / HotSearchConstants.HpFixedScale,
                GrowthHpCredit: growthHpCredit,
                GrowthRewardCount: growthRewardCount,
                CombatEndedTurn: endTurn,
                ProjectedBattleHpLost: projectedBattleHpLost,
                ProjectedBattlePotionCount: projectedBattlePotions,
                ExplicitPotionCount: optionalPaidCount,
                PlayerHp: 80,
                EnemyHp: 0,
                Score: 1000,
                PotionMask: potionMask,
                AmbergrisCount: 0)
            {
                HasCentiPrecision = true,
                NetPersistentHpDeltaCenti = netHpDeltaCenti,
                NetPotionOpportunityCostCenti = netPotionCostCenti,
                OptionalPaidPotionCount = optionalPaidCount,
                EndPlayerMaxHp = 90,
                RouteTurn = (byte)Math.Clamp(endTurn, 0, byte.MaxValue),
                RelicHpCredit = relicHpCredit,
                RelicSatisfiedPriority = relicSatisfiedPriority,
                AllGrowthTargetsSatisfied = allGrowthSatisfied,
                AllRelicTargetsSatisfied = allRelicSatisfied,
            };
        }

        static HotFastSummary MakeOngoingSummary(
            int playerHp,
            int playerMaxHp,
            int hpLost,
            int turn = 2,
            byte deathSaveUseCount = 0,
            byte emptyPotionSlots = 1,
            bool forfeitsGold = false,
            int potionInventoryCreditHp = 0,
            int activeRegenStacks = 0,
            ushort combatGeneratedPotionMask = 0)
        {
            return new HotFastSummary(
                playerHp: playerHp,
                playerMaxHp: playerMaxHp,
                playerBlock: 0,
                energy: 3,
                stars: 0,
                turn: turn,
                hpLost: hpLost,
                hpRecovered: 0,
                enemyHpSum: 20,
                enemyBlockSum: 0,
                deathSaveHpRestored: 0,
                outstandingStolen: 0,
                growthHpCredit: 0,
                growthRewardCount: 0,
                aliveEnemyCount: 1,
                revivingEnemyCount: 0,
                deathSaveUseCount: deathSaveUseCount,
                alchemizeCount: 0,
                emptyPotionSlots: emptyPotionSlots,
                forfeitsGold: forfeitsGold,
                outcome: HotCombatOutcome.Ongoing,
                potionInventoryCreditHp: potionInventoryCreditHp,
                activeRegenStacks: activeRegenStacks,
                combatGeneratedPotionMask: combatGeneratedPotionMask);
        }

        RunSuites1To6();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunSuites1To6()
        {
        // =========================================================================
        // Suite 1: Screenshot-like scenario (90/90 + BurningBlood(6) + StableSerum(9) + exact tie-break dominance)
        // =========================================================================
        {
            PostCombatRelicHealProfile burningBlood6 = new(UnconditionalHeal: 6, WoundedHeal: 0, WoundedHpPercent: 0);
            HotSearchPolicy screenshotPolicy = new(
                initialPlayerHp: 90,
                initialPlayerMaxHp: 90,
                postCombatRelicHeal: burningBlood6,
                effectivePotionPolicy: SolverPotionPolicy.Smart,
                emptyRootPotionSlots: 1,
                beltFullAtRoot: false,
                paidOptionalSlotMask: 0b0001,
                paidSlotMinSpendCenti: [900],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                paidSlotHealParam: [0]);

            HotTrackUpperBound uZero = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in screenshotPolicy);
            HotTrackUpperBound uPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in screenshotPolicy);
            Check(uZero.IsBounded && uZero.MaxValueCenti == 0 && uZero.MaxNetHpDeltaCenti == 0
                && uZero.MinProjectedBattleHpLost == 0 && uZero.MinProjectedBattlePotions == 0 && uZero.MinCombatEndedTurn == 1,
                $"Suite 1: expected U_zeroPaid=(0,0,hp>=0,pot>=0,t>=1), got ({uZero.IsBounded},{uZero.MaxValueCenti},{uZero.MaxNetHpDeltaCenti},{uZero.MinProjectedBattleHpLost},{uZero.MinProjectedBattlePotions},{uZero.MinCombatEndedTurn}).");
            Check(uPaid.IsBounded && uPaid.MaxValueCenti == -900 && uPaid.MaxNetHpDeltaCenti == 0
                && uPaid.MinProjectedBattleHpLost == 0 && uPaid.MinProjectedBattlePotions == 1 && uPaid.MinCombatEndedTurn == 1,
                $"Suite 1: expected U_paid=(-900,0,hp>=0,pot>=1,t>=1), got ({uPaid.IsBounded},{uPaid.MaxValueCenti},{uPaid.MaxNetHpDeltaCenti},{uPaid.MinProjectedBattleHpLost},{uPaid.MinProjectedBattlePotions},{uPaid.MinCombatEndedTurn}).");

            // P0-4: 1-paid win taking 1 raw HP dmg ties U_paid on (V,H)=(-900,0) but loses to a 0-dmg Turn-1 paid win on Step 7!
            HotRouteKey paidWin1Dmg = MakeCleanWinKey(
                netHpDeltaCenti: 0,
                netPotionCostCenti: 900,
                optionalPaidCount: 1,
                projectedBattleHpLost: 1,
                projectedBattlePotions: 1,
                endTurn: 1,
                potionMask: 0b0001);
            HotRouteKey paidWin0DmgTurn1 = MakeCleanWinKey(
                netHpDeltaCenti: 0,
                netPotionCostCenti: 900,
                optionalPaidCount: 1,
                projectedBattleHpLost: 0,
                projectedBattlePotions: 1,
                endTurn: 1,
                potionMask: 0b0001);
            Check(HotRouteQuality.Compare(in paidWin0DmgTurn1, in paidWin1Dmg, in screenshotPolicy) < 0,
                "Suite 1: 0-dmg 1-paid win MUST strictly beat 1-dmg 1-paid win under exact comparator.");
            Check(!HotEconomicUpperBounds.CannotBeat(in uPaid, in paidWin1Dmg, in screenshotPolicy, allowScoreTie: false)
                && !HotEconomicUpperBounds.CannotBeat(in uPaid, in paidWin1Dmg, in screenshotPolicy, allowScoreTie: true),
                "Suite 1 (P0-4): 1-dmg 1-paid win MUST NOT retire Paid track while 0-dmg 1-paid win remains possible.");
            Check(!HotEconomicUpperBounds.CannotBeat(in uPaid, in paidWin0DmgTurn1, in screenshotPolicy, allowScoreTie: false)
                && HotEconomicUpperBounds.CannotBeat(in uPaid, in paidWin0DmgTurn1, in screenshotPolicy, allowScoreTie: true),
                "Suite 1 (P0-4): 0-dmg Turn-1 1-paid win retires cross-pass Paid track (Score=0) while refusing strict Score-inclusive retirement.");
            Check(!HotEconomicUpperBounds.CannotBeat(in uZero, in paidWin1Dmg, in screenshotPolicy),
                "Suite 1: zeroPaid track MUST remain open (0 > -900) so solver focuses compute on finding 0-potion line.");

            // Global HotIncumbentBound updated from paidWin1Dmg and injected into zeroPaid search
            HotIncumbentBound globalInc = HotIncumbentBound.None;
            Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref globalInc, in paidWin1Dmg, in screenshotPolicy),
                "Suite 1: paidWin1Dmg must initialize global HotIncumbentBound.");
            Check(globalInc.HasCertifiedOverallBound && globalInc.BestOverallValueCenti == -900 && globalInc.BestOverallHpDeltaCenti == 0,
                $"Suite 1: unexpected incumbent ({globalInc.BestOverallValueCenti},{globalInc.BestOverallHpDeltaCenti}).");

            // In zeroPaid pass (allowPaid=false):
            // - 15 HP lost (75/90 -> 75+6=81/90 -> V=-900, NetHp=-900 < 0): PRUNED!
            // - 16 HP lost (74/90 -> 74+6=80/90 -> V=-1000 < -900): PRUNED!
            // - 14 HP lost (76/90 -> 76+6=82/90 -> V=-800 > -900): KEPT!
            HotFastSummary loss15 = MakeOngoingSummary(playerHp: 75, playerMaxHp: 90, hpLost: 15);
            HotFastSummary loss16 = MakeOngoingSummary(playerHp: 74, playerMaxHp: 90, hpLost: 16);
            HotFastSummary loss14 = MakeOngoingSummary(playerHp: 76, playerMaxHp: 90, hpLost: 14);
            Check(HotEvaluator.IsPrunedByCertifiedIncumbent(in loss15, 0, 0, 0, in globalInc, in screenshotPolicy, 0, allowPaidOptionalPotions: false),
                "Suite 1: zeroPaid branch losing 15 HP (V=-900, NetHp=-900 < 0) MUST be pruned by paid incumbent.");
            Check(HotEvaluator.IsPrunedByCertifiedIncumbent(in loss16, 0, 0, 0, in globalInc, in screenshotPolicy, 0, allowPaidOptionalPotions: false),
                "Suite 1: zeroPaid branch losing 16 HP (V=-1000 < -900) MUST be pruned by paid incumbent.");
            Check(!HotEvaluator.IsPrunedByCertifiedIncumbent(in loss14, 0, 0, 0, in globalInc, in screenshotPolicy, 0, allowPaidOptionalPotions: false),
                "Suite 1: zeroPaid branch losing 14 HP (V=-800 > -900) MUST be kept.");

            // If zeroPaid proves dead OR L2-bounded <= (-900, -900) (strictly worse on H < 0!), paidWin1Dmg strictly beats zeroPaid!
            HotTrackUpperBound deadZero = HotTrackUpperBound.Dead;
            HotTrackUpperBound l2ZeroMinus900 = new(true, -900, -900);
            Check(HotEconomicUpperBounds.CannotBeat(in deadZero, in paidWin1Dmg, in screenshotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in l2ZeroMinus900, in paidWin1Dmg, in screenshotPolicy)
                && HotEconomicUpperBounds.CannotBeatBound(in l2ZeroMinus900, in globalInc, in screenshotPolicy),
                "Suite 1: proven-dead or L2-bounded (-900,-900) zeroPaid track MUST strictly lose to paidWin1Dmg (-900,0) on Step 5b.");

            // P0-4 two-route Burning Blood regression: 90/90 + BurningBlood(6) taking 1 dmg vs 0 dmg BOTH have (V,H)=(0,0),
            // yet HotRouteQuality.Compare strictly prefers 0-dmg; solver MUST NOT early-stop after the 1-dmg win!
            HotRouteKey zeroWin1Dmg = MakeCleanWinKey(
                netHpDeltaCenti: 0,
                netPotionCostCenti: 0,
                optionalPaidCount: 0,
                projectedBattleHpLost: 1,
                projectedBattlePotions: 0,
                endTurn: 1);
            HotRouteKey zeroWin0Dmg = MakeCleanWinKey(
                netHpDeltaCenti: 0,
                netPotionCostCenti: 0,
                optionalPaidCount: 0,
                projectedBattleHpLost: 0,
                projectedBattlePotions: 0,
                endTurn: 1);
            Check(HotRouteQuality.Compare(in zeroWin0Dmg, in zeroWin1Dmg, in screenshotPolicy) < 0,
                "Suite 1 (P0-4): 0-dmg win MUST strictly beat 1-dmg BurningBlood win under HotRouteQuality.Compare.");
            Check(!HotRouteQuality.MeetsVictoryStopTarget(in zeroWin1Dmg, in screenshotPolicy)
                && !HotEconomicUpperBounds.CannotBeat(in uZero, in zeroWin1Dmg, in screenshotPolicy, allowScoreTie: false)
                && !HotEconomicUpperBounds.CannotBeat(in uZero, in zeroWin1Dmg, in screenshotPolicy, allowScoreTie: true),
                "Suite 1 (P0-4): 1-dmg BurningBlood win MUST NOT trigger MeetsVictoryStopTarget or CannotBeat while 0-dmg remains uncertified.");
            Check(HotRouteQuality.MeetsVictoryStopTarget(in zeroWin0Dmg, in screenshotPolicy)
                && HotEconomicUpperBounds.CannotBeat(in uPaid, in zeroWin0Dmg, in screenshotPolicy, allowScoreTie: false),
                "Suite 1 (P0-4): 0-dmg 0-potion Turn-1 win meets PlayerTarget and strictly retires Paid track (-900 < 0).");
        }

        // =========================================================================
        // Suite 2: End-to-end RunBeamPass L2 unavoidable-damage prefix proof (DOP=1 == DOP=4)
        //          + Full-HP vs Wounded BurningBlood early-stop contrast
        // =========================================================================
        {
            static (HotRootBundle Bundle, HotSearchPolicy Policy) BuildSynthetic2TurnFight(
                int playerHp,
                int playerMaxHp,
                int enemyHp,
                short enemyDamage,
                PostCombatRelicHealProfile postHeal)
            {
                HotCardEffectOp[] ops = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                static HotCardDef MakeStrike(ushort id, string entry) => new()
                {
                    DefId = id,
                    CanonicalDefId = id,
                    Entry = entry,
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
                    OpCount = 1,
                    CalcVarKind = 0,
                    CustomHandlerId = 0,
                    OrderedVarNames = [],
                    BaseVarValues = [],
                    UpgradedVarValues = [],
                    IsAllowedInBlitz = true,
                };
                HotCardDef strike1 = MakeStrike(1, "SYNTH_STRIKE_1");
                HotCardDef strike2 = MakeStrike(2, "SYNTH_STRIKE_2");
                HotCardDef strike3 = MakeStrike(3, "SYNTH_STRIKE_3");
                HotMonsterNode hitNode = new()
                {
                    NodeId = 0,
                    MoveId = "SYNTH_HIT",
                    NodeKind = HotMonsterNodeKind.Move,
                    BaseDamage = enemyDamage,
                    Repeats = 1,
                    Attacks = [new HotMonsterAttack(enemyDamage, 1)],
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
                HotMonsterMachine machine = new()
                {
                    MonsterDefId = 1,
                    MonsterEntry = "SYNTH_BUG",
                    InitialNode = 0,
                    Nodes = [hitNode],
                    NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["SYNTH_HIT"] = 0 },
                };
                HotMonsterDef monsterDef = new()
                {
                    DefId = 1,
                    Entry = "SYNTH_BUG",
                    TypeName = "SynthBug",
                    StateKind = HotMonsterStateKind.None,
                    MachineIndex = 0,
                };

                byte[][] relicHooksByBit = new byte[64][];
                for (int b = 0; b < 64; b++)
                    relicHooksByBit[b] = [];

                HotRules rules = new()
                {
                    Cards = [null!, strike1, strike2, strike3],
                    Powers = [null!],
                    Relics = [null!],
                    Potions = [null!],
                    Orbs = [null!],
                    Enchantments = [null!],
                    Afflictions = [null!],
                    Monsters = [null!, monsterDef],
                    EffectOps = ops,
                    MonsterMachines = [machine],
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
                    BaseMaxEnergy = 2,
                    BaseHandDraw = 3,
                    EnemySlotNames = ["E0"],
                    EnemyMonsterEntries = ["SYNTH_BUG"],
                    RootPets = [],
                    RootAllyOwnerSlots = [],
                    CoverageManifest = new HotCoverageManifest
                    {
                        SupportedCardDefs = [true, true, true, true],
                        SupportedPowerDefs = [true],
                        SupportedRelicDefs = [true],
                        SupportedMonsterDefs = [true, true],
                        IsRootFullySupported = true,
                        UnsupportedReasons = [],
                    },
                    CardDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal)
                    {
                        ["SYNTH_STRIKE_1"] = 1,
                        ["SYNTH_STRIKE_2"] = 2,
                        ["SYNTH_STRIKE_3"] = 3,
                    },
                    PowerDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal),
                    RelicDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal),
                    MonsterDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal) { ["SYNTH_BUG"] = 1 },
                    HasAnyHealOrUnknownGeneration = false,
                    HasNonPotionHealOrUnknownGeneration = false,
                    HasNonDeathSaveHealOrUnknown = false,
                    HasNonPotionNonDeathSaveHealOrUnknown = false,
                    PostCombatRelicUnconditionalHeal = postHeal.UnconditionalHeal,
                    PostCombatRelicWoundedHeal = postHeal.WoundedHeal,
                    PostCombatRelicWoundedHpPercent = postHeal.WoundedHpPercent,
                };

                CombatHotState st = default;
                st.CombatFlags = HotCombatFlags.IsInProgress;
                st.CurrentSide = HotCombatSide.Player;
                st.PlayerPhase = (byte)PlayerTurnPhase.Play;
                st.RoundNumber = 1;
                st.PlayerTurnNumber = 1;
                st.Energy = 2;
                st.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 2;
                st.Counters[(int)HotCounterSlot.BaseHandDraw] = 3;
                st.MaxHandSize = 10;
                st.NextCardUid = 50;
                st.Player = new HotCreature
                {
                    CombatId = 1,
                    CurrentHp = playerHp,
                    MaxHp = playerMaxHp,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster | HotCreatureFlags.IsPlayer,
                    SlotIdx = 0,
                };
                st.EnemyCount = 1;
                st.RosterCount = 1;
                st.ActiveEnemyRoster[0] = 0;
                st.Enemies[0] = new HotEnemy
                {
                    Vital = new HotCreature
                    {
                        CombatId = 10,
                        CurrentHp = enemyHp,
                        MaxHp = enemyHp,
                        Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                        SlotIdx = 3,
                    },
                    MonsterDefId = 1,
                    CurrentMoveNode = 0,
                    Flags = HotEnemyFlags.Awake,
                };
                // Distinct cards in hand/draw ensure DuplicateCardsPruned == 0 for P1-7 certified L2 proof.
                for (ushort i = 0; i < 3; i++)
                    HotPiles.AddCard(ref st, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(i + 1), BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, st.HandCount);
                for (ushort i = 0; i < 3; i++)
                    HotPiles.AddCard(ref st, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(i + 4), BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, st.DrawCount);

                HotSearchPolicy pol = new(
                    initialPlayerHp: playerHp,
                    initialPlayerMaxHp: playerMaxHp,
                    postCombatRelicHeal: postHeal,
                    effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    canStopAtHpTarget: true);
                return (new HotRootBundle(rules, st, null), pol);
            }

            static HotPassOutcome RunSyntheticPass(HotRootBundle bundle, in HotSearchPolicy pol, int dop)
            {
                HotEvalLookup lookup = new(bundle.Rules);
                using HotNodeArena nodes = new();
                using PackedStateArena arenaA = new();
                using PackedStateArena arenaB = new();
                PackedStateArena main = arenaA, compact = arenaB;
                using HotTranspositionTable tt = new();
                using HotBeamRetention retention = new();
                using HotParallelExpander expander = new(dop);
                HotIncumbentBound inc = HotIncumbentBound.None;
                HotSearchBudget budget = new(Stopwatch.StartNew(), 10_000, CancellationToken.None);
                SolverSearchProfile profile = SolverSearchProfile.Wide(64, 50_000);
                return HotSearchCoordinator.RunBeamPass(
                    bundle, in pol, in lookup, [], profile, budget,
                    nodes, ref main, ref compact, tt, retention, expander, null,
                    beamWidth: 64, maxNodesForPass: 50_000,
                    allowPaidOptionalPotions: false, allowZeroCostOptionalPotions: false, allowForcedPotions: false,
                    maxPotionUses: 0, disableTt: false, evalMode: HotEvalMode.Balanced, preferPotionBuckets: false,
                    ref inc, progressCallback: null, phaseLabel: "SynthL2", reviewedOffset: 0,
                    enableTurnBoundaryRollouts: false, rolloutHorizonTurns: 0);
            }

            // 2a: 80/90, no heal, Turn 1 unavoidable 4 HP damage, Turn 2 lethal -> L2 certifies (-400,-400) and stops!
            var (bundle4, pol4) = BuildSynthetic2TurnFight(80, 90, enemyHp: 16, enemyDamage: 4, postHeal: default);
            HotPassOutcome outDop1 = RunSyntheticPass(bundle4, in pol4, dop: 1);
            HotPassOutcome outDop4 = RunSyntheticPass(bundle4, in pol4, dop: 4);
            Check(outDop1.HasVictory && outDop1.BestKey.ProjectedBattleHpLost == 4
                && outDop1.StopReason == SearchStopReason.CertifiedCompletion
                && outDop1.ProvableZeroPaidUpperBound.IsBounded
                && outDop1.ProvableZeroPaidUpperBound.MaxValueCenti == -400
                && outDop1.ProvableZeroPaidUpperBound.MaxNetHpDeltaCenti == -400,
                $"Suite 2a: expected CertifiedCompletion with L2 bound (-400,-400), got won={outDop1.HasVictory}, hpLost={outDop1.BestKey.ProjectedBattleHpLost}, stop={outDop1.StopReason}, bound=({outDop1.ProvableZeroPaidUpperBound.IsBounded},{outDop1.ProvableZeroPaidUpperBound.MaxValueCenti},{outDop1.ProvableZeroPaidUpperBound.MaxNetHpDeltaCenti}).");
            Check(outDop1.BestKey == outDop4.BestKey
                && outDop1.StopReason == outDop4.StopReason
                && outDop1.Stats.ExpandedParents == outDop4.Stats.ExpandedParents
                && outDop1.Stats.Transitions == outDop4.Stats.Transitions
                && outDop1.ProvableZeroPaidUpperBound.MaxValueCenti == outDop4.ProvableZeroPaidUpperBound.MaxValueCenti,
                "Suite 2a: L2 synthetic pass violated exact DOP=1 == DOP=4 parity.");

            // 2b: Wounded 80/90 + BurningBlood(6) + Turn 1 unavoidable 1 HP dmg -> static MeetsVictoryStopTarget is FALSE (+500 < +600),
            //     yet L2 certifies (+500, +500) at Turn 1 boundary and stops on Turn 2 win with CertifiedCompletion!
            PostCombatRelicHealProfile bb6 = new(6, 0, 0);
            var (bundleWounded, polWounded) = BuildSynthetic2TurnFight(80, 90, enemyHp: 16, enemyDamage: 1, postHeal: bb6);
            HotPassOutcome outWounded = RunSyntheticPass(bundleWounded, in polWounded, dop: 1);
            HotRouteKey woundedKey = outWounded.BestKey;
            Check(outWounded.HasVictory && woundedKey.NetPersistentHpDeltaCenti == 500
                && !HotRouteQuality.MeetsVictoryStopTarget(in woundedKey, in polWounded)
                && outWounded.StopReason == SearchStopReason.CertifiedCompletion
                && outWounded.ProvableZeroPaidUpperBound.MaxValueCenti == 500,
                $"Suite 2b: wounded BurningBlood 1-dmg win must NOT pass static target yet MUST certify via L2 (+500), got netHp={woundedKey.NetPersistentHpDeltaCenti}, stop={outWounded.StopReason}, bound={outWounded.ProvableZeroPaidUpperBound.MaxValueCenti}.");
        }

        // =========================================================================
        // Suite 3: Soundness counterexample redlines (0 false stop / 0 false prune)
        // =========================================================================
        {
            // 3a: DetachedCards & HistoryCourseCard containing Feed / NotYet / Alchemize / Discovery
            HotCardDef[] detachedCardDefs =
            [
                null!,
                MakeSyntheticCardDef(1, "SYNTH_STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, baseDamage: 6),
                new HotCardDef
                {
                    DefId = 2, CanonicalDefId = 2, Entry = "FEED", CardId = HotCustomCardId.Feed,
                    Type = CardType.Attack, Target = TargetType.AnyEnemy, BaseCost = 1, UpgradedCost = 1, BaseStarCost = -1,
                    BaseKeywords = 0, BaseDamage = 10, UpgradedDamage = 12, BaseBlock = 0, UpgradedBlock = 0, BaseMagic = 3, UpgradedMagic = 4,
                    BaseHits = 1, UpgradedHits = 1, HookMask = HotHookMask.None, CanHealPlayer = true, CanGenerateUnknown = false,
                    SetupWeight = 0, OpStart = 0, OpCount = 0, CalcVarKind = 0, CustomHandlerId = 0,
                    OrderedVarNames = [], BaseVarValues = [], UpgradedVarValues = [], IsAllowedInBlitz = true,
                },
                new HotCardDef
                {
                    DefId = 3, CanonicalDefId = 3, Entry = "ALCHEMIZE", CardId = HotCustomCardId.Alchemize,
                    Type = CardType.Skill, Target = TargetType.Self, BaseCost = 1, UpgradedCost = 0, BaseStarCost = -1,
                    BaseKeywords = 0, BaseDamage = 0, UpgradedDamage = 0, BaseBlock = 0, UpgradedBlock = 0, BaseMagic = 0, UpgradedMagic = 0,
                    BaseHits = 1, UpgradedHits = 1, HookMask = HotHookMask.None, CanHealPlayer = false, CanGenerateUnknown = true,
                    SetupWeight = 0, OpStart = 0, OpCount = 0, CalcVarKind = 0, CustomHandlerId = 0,
                    OrderedVarNames = [], BaseVarValues = [], UpgradedVarValues = [], IsAllowedInBlitz = true,
                },
                new HotCardDef
                {
                    DefId = 4, CanonicalDefId = 4, Entry = "DISCOVERY", CardId = HotCustomCardId.Discovery,
                    Type = CardType.Skill, Target = TargetType.Self, BaseCost = 1, UpgradedCost = 1, BaseStarCost = -1,
                    BaseKeywords = 0, BaseDamage = 0, UpgradedDamage = 0, BaseBlock = 0, UpgradedBlock = 0, BaseMagic = 0, UpgradedMagic = 0,
                    BaseHits = 1, UpgradedHits = 1, HookMask = HotHookMask.None, CanHealPlayer = false, CanGenerateUnknown = true,
                    SetupWeight = 0, OpStart = 0, OpCount = 0, CalcVarKind = 0, CustomHandlerId = 0,
                    OrderedVarNames = [], BaseVarValues = [], UpgradedVarValues = [], IsAllowedInBlitz = true,
                },
            ];
            CombatHotState cleanHot = default;
            HotPiles.AddCard(ref cleanHot, new HotCard { CardDefId = 1, CardUid = 1 }, HotPileKind.Hand, 0);

            HotColdSidecar detachedFeed = new(DetachedCards: [new HotCard { CardDefId = 2, CardUid = 2 }]);
            HotRootBuilder.ComputeHealAndUnknownFlags(in cleanHot, detachedFeed, detachedCardDefs, [null!], [null!], [], [null!],
                out bool fAny, out bool fNonPot, out bool fNonDs, out bool fNonPotNonDs, out bool fNonPotNonDsHeal);
            Check(fAny && fNonPot && fNonDs && fNonPotNonDs && fNonPotNonDsHeal,
                "Suite 3a: DetachedCards containing Feed MUST set all five heal/unknown flags.");

            CombatHotState historyCourseAlch = cleanHot;
            historyCourseAlch.CombatFlags |= HotCombatFlags.HasHistoryCourseCard;
            historyCourseAlch.HistoryCourseCard = new HotCard { CardDefId = 3, CardUid = 3 };
            HotRootBuilder.ComputeHealAndUnknownFlags(in historyCourseAlch, null, detachedCardDefs, [null!], [null!], [], [null!],
                out fAny, out fNonPot, out fNonDs, out fNonPotNonDs, out fNonPotNonDsHeal);
            Check(fAny && fNonPot && fNonDs && fNonPotNonDs && fNonPotNonDsHeal,
                "Suite 3a: HistoryCourseCard containing Alchemize MUST set all five heal/unknown flags.");

            CombatHotState discoveryHot = cleanHot;
            HotPiles.AddCard(ref discoveryHot, new HotCard { CardDefId = 4, CardUid = 4 }, HotPileKind.Hand, 1);
            HotRootBuilder.ComputeHealAndUnknownFlags(in discoveryHot, null, detachedCardDefs, [null!], [null!], [], [null!],
                out fAny, out fNonPot, out fNonDs, out fNonPotNonDs, out fNonPotNonDsHeal);
            Check(fAny && fNonPot && fNonDs && fNonPotNonDs && !fNonPotNonDsHeal,
                "Suite 3a: Discovery MUST set L2/L3 heal-or-unknown flags while leaving HasNonPotionNonDeathSaveHeal false.");

            // 3b: In-deck heal/gen (Reaper / Feed / Alchemize) -> both tracks Unbounded, MeetsVictoryStopTarget == false
            HotSearchPolicy deckHealPolicy = new(
                initialPlayerHp: 90, initialPlayerMaxHp: 90,
                hasNonDeathSaveHealOrUnknown: true,
                hasNonPotionNonDeathSaveHealOrUnknown: true,
                paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0]);
            HotRouteKey zeroWin0 = MakeCleanWinKey(0, 0, optionalPaidCount: 0, projectedBattleHpLost: 0);
            Check(!HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in deckHealPolicy).IsBounded
                && !HotEconomicUpperBounds.ComputeStaticPaidCeiling(in deckHealPolicy).IsBounded
                && !HotRouteQuality.MeetsVictoryStopTarget(in zeroWin0, in deckHealPolicy),
                "Suite 3b: in-deck heal/unknown generation (Reaper/Feed/Discovery) MUST keep both tracks Unbounded and never early-stop.");

            HotSearchPolicy alchemizePolicy = new(
                initialPlayerHp: 90, initialPlayerMaxHp: 90,
                hasAlchemizeInDeck: true, hasSozu: false);
            Check(!HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in alchemizePolicy).IsBounded
                && !HotEconomicUpperBounds.ComputeStaticPaidCeiling(in alchemizePolicy).IsBounded
                && !HotRouteQuality.MeetsVictoryStopTarget(in zeroWin0, in alchemizePolicy),
                "Suite 3b: Alchemize without Sozu MUST keep both tracks Unbounded and never early-stop.");

            // 3c: Paid EntropicBrew / AttackPotion keeps Paid Unbounded while keeping ZeroPaid bounded & L3-prunable!
            HotSearchPolicy entropicPolicy = new(
                initialPlayerHp: 90, initialPlayerMaxHp: 90,
                paidOptionalSlotMask: 0b0001,
                paidEntropicBrewSlotMask: 0b0001,
                paidUnknownGenSlotMask: 0b0001,
                paidSlotMinSpendCenti: [1800],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                paidSlotHealParam: [0]);
            HotTrackUpperBound entZero = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in entropicPolicy);
            HotTrackUpperBound entPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in entropicPolicy);
            Check(entZero.IsBounded && entZero.MaxValueCenti == 0 && !entPaid.IsBounded,
                "Suite 3c: paid EntropicBrew/AttackPotion MUST keep Paid Unbounded while ZeroPaid remains bounded.");
            HotIncumbentBound entInc = HotIncumbentBound.None;
            Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref entInc, in zeroWin0, in entropicPolicy),
                "Suite 3c: ZeroPaid incumbent update must remain active even with paid EntropicBrew on belt.");
            HotFastSummary hurtNode = MakeOngoingSummary(70, 90, hpLost: 20);
            Check(HotEvaluator.IsPrunedByCertifiedIncumbent(in hurtNode, 0, 0, 0, in entInc, in entropicPolicy, 0, allowPaidOptionalPotions: false)
                && !HotEvaluator.IsPrunedByCertifiedIncumbent(in hurtNode, 0, 0, 0, in entInc, in entropicPolicy, 0, allowPaidOptionalPotions: true),
                "Suite 3c: paid EntropicBrew MUST prune dominated zeroPaid branches while NEVER pruning paid-allowed branches with EntropicBrew unused.");

            // 3d: Wounded BurningBlood(6) at 80/90: 1-dmg win (85/90, +500) MUST NOT stop early (0-dmg reaches 86/90, +600)
            HotSearchPolicy woundedBb = new(80, 90, postCombatRelicHeal: new PostCombatRelicHealProfile(6, 0, 0));
            HotRouteKey wounded1Dmg = MakeCleanWinKey(500, 0, projectedBattleHpLost: 1);
            Check(!HotRouteQuality.MeetsVictoryStopTarget(in wounded1Dmg, in woundedBb)
                && !HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in woundedBb), in wounded1Dmg, in woundedBb),
                "Suite 3d: wounded 80/90 + BurningBlood(6) taking 1 HP dmg (+500 < +600) MUST NOT stop early.");

            // 3e: Unsatisfied RelicTargets (allowance 6 & 0-allowance Priority-1), GrowthTargets, and Theft PreserveResources
            HotSearchPolicy penNibAllowance6 = new(90, 90, relicTargets: [new HotRelicTargetEntry(RelicCounterId.PenNib, 0, 10, 9, 9, 1, 6)]);
            HotRouteKey unsatPenNib = MakeCleanWinKey(0, 0, allRelicSatisfied: false);
            Check(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in penNibAllowance6).MaxValueCenti == 600
                && !HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in penNibAllowance6), in unsatPenNib, in penNibAllowance6),
                "Suite 3e: unsatisfied PenNib (allowance 6) MUST NOT stop early.");

            HotSearchPolicy penNibAllowance0 = new(90, 90, relicTargets: [new HotRelicTargetEntry(RelicCounterId.PenNib, 0, 10, 9, 9, 1, 0)]);
            Check(!HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in penNibAllowance0), in unsatPenNib, in penNibAllowance0),
                "Suite 3e: unsatisfied 0-allowance Priority-1 PenNib MUST NOT stop early.");

            // P1-8: RequiredRewards is a lower target, NOT an upper bound on realized growth (2 HandOfGreed kills pay 2000 > 1000).
            HotSearchPolicy boundedGrowthPol = new(90, 90, effectiveGrowthBudgets: new GrowthValues(HandOfGreed: 10), requiredGrowthCounts: [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            HotRouteKey unsatGrowth = MakeCleanWinKey(0, 0, allGrowthSatisfied: false);
            Check(!HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in boundedGrowthPol).IsBounded
                && !HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in boundedGrowthPol), in unsatGrowth, in boundedGrowthPol),
                "Suite 3e (P1-8): required-only GrowthTarget MUST stay Unbounded so multi-kill/replay growth upside is never capped.");

            HotSearchPolicy unboundedGrowthPol = new(90, 90, hasUnboundedPureGrowthTargets: true);
            Check(!HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in unboundedGrowthPol).IsBounded,
                "Suite 3e: unbounded GrowthTarget MUST stay Unbounded.");

            HotSearchPolicy theftPolicy = new(90, 90, theftPolicy: SolverTheftPolicy.PreserveResources);
            HotRouteKey dirtyTheft = MakeCleanWinKey(0, 0, outstandingStolen: 15);
            HotRouteKey forfeitTheft = MakeCleanWinKey(0, 0, forfeitsGold: true);
            HotRouteKey cleanTheft = MakeCleanWinKey(0, 0, outstandingStolen: 0, forfeitsGold: false);
            Check(!HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in theftPolicy), in dirtyTheft, in theftPolicy)
                && !HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in theftPolicy), in forfeitTheft, in theftPolicy),
                "Suite 3e: stolen gold / forfeited gold MUST NOT early-stop under PreserveResources.");
            HotIncumbentBound theftInc = HotIncumbentBound.None;
            Check(!HotEvaluator.TryUpdateCertifiedIncumbent(ref theftInc, in dirtyTheft, in theftPolicy)
                && HotEvaluator.TryUpdateCertifiedIncumbent(ref theftInc, in cleanTheft, in theftPolicy)
                && theftInc.HasCleanTheftIncumbent,
                "Suite 3e: only clean theft victory may establish HasCleanTheftIncumbent.");
            HotFastSummary forfeitNode = MakeOngoingSummary(90, 90, hpLost: 0, forfeitsGold: true);
            Check(HotEvaluator.IsPrunedByCertifiedIncumbent(in forfeitNode, 0, 0, 0, in theftInc, in theftPolicy),
                "Suite 3e: irreversible ForfeitsGold node MUST be pruned once clean theft victory is established.");

            // 3f: Cheaper paid potion upside (Duplicator 18 vs StableSerum 9), FruitJuice upside (+5/+5, cost 16), full-belt replacement credit, non-full belt L3
            HotSearchPolicy twoPotionPol = new(
                90, 90,
                emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 9,
                paidOptionalSlotMask: 0b0011,
                paidSlotMinSpendCenti: [1800, 900],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone, HotEconomicUpperBounds.HealKindNone],
                paidSlotHealParam: [0, 0]);
            HotRouteKey dupWin = MakeCleanWinKey(0, 1800, optionalPaidCount: 1, potionMask: 0b0001);
            Check(HotEconomicUpperBounds.ComputeStaticPaidCeiling(in twoPotionPol).MaxValueCenti == -900
                && !HotEconomicUpperBounds.CannotBeat(HotEconomicUpperBounds.ComputeStaticPaidCeiling(in twoPotionPol), in dupWin, in twoPotionPol),
                "Suite 3f: 1-paid win using Duplicator(18) MUST NOT retire Paid track when StableSerum(9) is still available.");
            // Non-full belt with BaseReplacementCreditCenti=900 MUST NOT disable L3!
            HotIncumbentBound nonFullInc = HotIncumbentBound.None;
            Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref nonFullInc, in zeroWin0, in twoPotionPol)
                && HotEvaluator.IsPrunedByCertifiedIncumbent(in hurtNode, 0, 0, 0, in nonFullInc, in twoPotionPol, 0, allowPaidOptionalPotions: true),
                "Suite 3f: non-full belt (emptyRootSlots=1) with ReplacementCredit=900 MUST NOT disable L3 pruning.");

            HotSearchPolicy fruitJuicePol = new(
                90, 90,
                paidOptionalSlotMask: 0b0001,
                paidHealPotionSlotMask: 0b0001,
                paidFruitJuiceSlotMask: 0b0001,
                paidSlotMinSpendCenti: [1600],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice],
                paidSlotHealParam: [5]);
            // FruitJuice (+5 HP +5 MaxHP = 5*(100+200)=+1500 gross, -1600 cost = -100 net > -900 StableSerum win!)
            HotRouteKey serumWin = MakeCleanWinKey(0, 900, optionalPaidCount: 1, potionMask: 0b0010);
            HotTrackUpperBound fjPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in fruitJuicePol);
            Check(fjPaid.IsBounded && fjPaid.MaxValueCenti == -100
                && !HotEconomicUpperBounds.CannotBeat(in fjPaid, in serumWin, in fruitJuicePol),
                $"Suite 3f: FruitJuice(16) has -100 net upside over -900 paid win (got {fjPaid.MaxValueCenti}), MUST NOT retire Paid track.");

            HotSearchPolicy fruitJuiceCheapPol = new(
                90, 90,
                paidOptionalSlotMask: 0b0001,
                paidHealPotionSlotMask: 0b0001,
                paidFruitJuiceSlotMask: 0b0001,
                paidSlotMinSpendCenti: [1400],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice],
                paidSlotHealParam: [5]);
            HotTrackUpperBound fjCheapPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in fruitJuiceCheapPol);
            Check(fjCheapPaid.IsBounded && fjCheapPaid.MaxValueCenti == 100
                && !HotEconomicUpperBounds.CannotBeat(in fjCheapPaid, in zeroWin0, in fruitJuiceCheapPol),
                $"Suite 3f: FruitJuice(14) has +100 net upside over 0-paid win (got {fjCheapPaid.MaxValueCenti}), MUST NOT stop early.");

            HotSearchPolicy fullBeltDropPol = new(
                90, 90,
                emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                paidOptionalSlotMask: 0b0001,
                paidSlotMinSpendCenti: [900],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                paidSlotHealParam: [0]);
            // Full belt + 9 HP drop credit: 0-paid gets V=0, NetHp=0; 1-paid frees a slot -> NetHp=+900, Cost=900 -> V=0, NetHp=+900 > 0!
            HotTrackUpperBound fbPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in fullBeltDropPol);
            Check(fbPaid.IsBounded && fbPaid.MaxValueCenti == 0 && fbPaid.MaxNetHpDeltaCenti == 900
                && !HotEconomicUpperBounds.CannotBeat(in fbPaid, in zeroWin0, in fullBeltDropPol),
                "Suite 3f: full-belt guaranteed drop (replacement=900) lets 1-paid win tie V=0 with higher NetHp=+900; MUST NOT stop early.");
        }

        // =========================================================================
        // Suite 4: FairyInABottle / LizardTail MUST NOT disable HotIncumbentBound
        // =========================================================================
        {
            HotRelicDef[] relics =
            [
                null!,
                new HotRelicDef
                {
                    DefId = 1, RelicId = HotRelicId.LizardTail, Entry = "LIZARD_TAIL",
                    HookMask = HotHookMask.None, IsStateful = true, IsTracked = true,
                    CanHealPlayer = true, CanGenerateUnknown = false,
                },
            ];
            HotPotionDef[] potions =
            [
                null!,
                new HotPotionDef
                {
                    DefId = 1, PotionId = HotCustomPotionId.FairyInABottle, CustomPotionId = HotCustomPotionId.FairyInABottle,
                    Entry = "FAIRY_IN_A_BOTTLE", Target = TargetType.Self,
                    CanHealPlayer = true, CanGenerateUnknown = false, IsCombatUsable = false,
                },
            ];
            CombatHotState dsHot = default;
            dsHot.PotionSlotCount = 2;
            dsHot.Potions[0] = 1; // FairyInABottle
            HotActiveRelic[] activeRelics = [new HotActiveRelic(1, 0)]; // LizardTail

            HotRootBuilder.ComputeHealAndUnknownFlags(
                in dsHot, null, [null!], [null!], relics, activeRelics, potions,
                out bool anyHeal, out bool nonPotHeal, out bool nonDsHeal, out bool nonPotNonDsHeal, out bool nonPotNonDsHealOnly);
            Check(anyHeal && nonPotHeal && !nonDsHeal && !nonPotNonDsHeal && !nonPotNonDsHealOnly,
                $"Suite 4: Fairy/LizardTail must set HasAny=true, HasNonPot=true, HasNonDeathSave=false, HasNonPotNonDeathSave=false; got ({anyHeal},{nonPotHeal},{nonDsHeal},{nonPotNonDsHeal},{nonPotNonDsHealOnly}).");

            HotSearchPolicy dsPolicy = new(
                90, 90,
                hasNonDeathSaveHealOrUnknown: nonDsHeal,
                hasNonPotionNonDeathSaveHealOrUnknown: nonPotNonDsHeal);
            HotIncumbentBound dsInc = HotIncumbentBound.None;
            HotRouteKey cleanWin = MakeCleanWinKey(-200, 0, projectedBattleHpLost: 2);
            Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref dsInc, in cleanWin, in dsPolicy),
                "Suite 4: Fairy/LizardTail MUST NOT prevent HotIncumbentBound updates.");
            HotFastSummary worseNode = MakeOngoingSummary(85, 90, hpLost: 5);
            HotFastSummary deathSaveNode = MakeOngoingSummary(88, 90, hpLost: 2, deathSaveUseCount: 1);
            Check(HotEvaluator.IsPrunedByCertifiedIncumbent(in worseNode, 0, 0, 0, in dsInc, in dsPolicy)
                && HotEvaluator.IsPrunedByCertifiedIncumbent(in deathSaveNode, 0, 0, 0, in dsInc, in dsPolicy),
                "Suite 4: Fairy/LizardTail MUST actively prune worse HP branches AND DeathSaveUseCount>0 branches.");
        }

        // =========================================================================
        // Suite 5: LocalChoiceTt exact PackedEquals verification & wasLosslesslyExhausted certification
        // =========================================================================
        {
            using HotExpansionWorkspace ws = new();
            ws.PrepareParents(1);
            ws.ResetWave();

            byte[] bytesA = [1, 2, 3, 4, 5, 6, 7, 8];
            byte[] bytesB = [1, 2, 3, 4, 5, 6, 7, 9]; // different bytes!
            HotColdSidecar coldA = new(DecimalVars: [new HotDecimalVarEntry(1, 1.0m)]);
            HotColdSidecar coldB = new(DecimalVars: [new HotDecimalVarEntry(1, 2.0m)]);
            HotHash128 forcedSameHash = new(0x1111_2222_3333_4444UL, 0x5555_6666_7777_8888UL);

            // Insert (bytesA, coldA)
            Check(HotParallelExpander.TryProbeLocalChoiceTt(ws, forcedSameHash, bytesA, coldA, out int slot0) && slot0 >= 0,
                "Suite 5: first LocalChoiceTt probe must succeed.");
            Span<byte> buf0 = ws.ChoiceArena.Reserve(bytesA.Length);
            bytesA.CopyTo(buf0);
            HotStateHandle h0 = ws.ChoiceArena.CommitReserved(bytesA.Length);
            HotParallelExpander.RecordLocalChoiceTt(ws, slot0, forcedSameHash, h0, coldA);

            // Exact duplicate (bytesA, coldA) -> deduplicated with 0 WaveUnverifiedChoicePrunes!
            Check(!HotParallelExpander.TryProbeLocalChoiceTt(ws, forcedSameHash, bytesA, coldA, out _)
                && ws.WaveUnverifiedChoicePrunes == 0,
                "Suite 5: identical packed bytes + cold MUST dedup with WaveUnverifiedChoicePrunes == 0.");

            // Simulated 128-bit hash collision (bytesB, coldA) -> MUST NOT be falsely pruned!
            Check(HotParallelExpander.TryProbeLocalChoiceTt(ws, forcedSameHash, bytesB, coldA, out int slot1) && slot1 >= 0 && slot1 != slot0,
                "Suite 5: simulated hash collision with different bytes MUST NOT be pruned by LocalChoiceTt.");

            // Same packed bytes, different cold sidecar (bytesA, coldB) -> MUST NOT be falsely pruned!
            Check(HotParallelExpander.TryProbeLocalChoiceTt(ws, forcedSameHash, bytesA, coldB, out int slot2) && slot2 >= 0,
                "Suite 5: different cold sidecar MUST NOT be pruned by LocalChoiceTt.");

            // CanCertifyLosslessExhaustion & CanCertifyNoVictoryExhaustion rules
            HotWaveStats exactTtAndInc = new() { TranspositionPrunes = 12, FingerprintOnlyTranspositionPrunes = 0, IncumbentPrunes = 7 };
            HotWaveStats fpTt = new() { TranspositionPrunes = 12, FingerprintOnlyTranspositionPrunes = 1 };
            HotWaveStats unverifiedChoice = new() { UnverifiedChoicePrunes = 1 };
            HotWaveStats dupPruned = new() { DuplicateCardsPruned = 1 };
            HotWaveStats noOpPotPruned = new() { NoOpPotionsPruned = 1 };

            Check(HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: true, hasBestFallback: true, hadExternalIncumbent: false, in exactTtAndInc),
                "Suite 5: exact TT + sound IncumbentPrunes with victory MUST allow wasLosslesslyExhausted.");
            Check(HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: false, hasBestFallback: true, hadExternalIncumbent: true, in exactTtAndInc),
                "Suite 5: exact TT + sound IncumbentPrunes with external incumbent MUST allow wasLosslesslyExhausted.");
            Check(!HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: false, hasBestFallback: true, hadExternalIncumbent: false, in exactTtAndInc),
                "Suite 5: IncumbentPrunes > 0 without victory or external incumbent MUST reject wasLosslesslyExhausted.");
            Check(!HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: true, hasBestFallback: true, hadExternalIncumbent: false, in fpTt),
                "Suite 5: FingerprintOnlyTranspositionPrunes > 0 MUST reject wasLosslesslyExhausted.");
            Check(!HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: true, hasBestFallback: true, hadExternalIncumbent: false, in unverifiedChoice),
                "Suite 5: UnverifiedChoicePrunes > 0 MUST reject wasLosslesslyExhausted.");
            Check(!HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: true, hasBestFallback: true, hadExternalIncumbent: false, in dupPruned)
                && !HotSearchCoordinator.CanCertifyNoVictoryExhaustion(
                    false, false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasBestFallback: true, in dupPruned),
                "Suite 5 (P1-7): DuplicateCardsPruned > 0 MUST reject both lossless and no-victory exhaustion certificates.");
            Check(!HotSearchCoordinator.CanCertifyLosslessExhaustion(
                    false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasVictory: true, hasBestFallback: true, hadExternalIncumbent: false, in noOpPotPruned)
                && !HotSearchCoordinator.CanCertifyNoVictoryExhaustion(
                    false, false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasBestFallback: true, in noOpPotPruned),
                "Suite 5 (P1-6): NoOpPotionsPruned > 0 MUST reject both lossless and no-victory exhaustion certificates.");
            Check(!HotSearchCoordinator.CanCertifyNoVictoryExhaustion(
                    false, false, false, false, false, false, SearchStopReason.None, false, false, SearchBoundaryReason.None,
                    hasBestFallback: true, in exactTtAndInc),
                "Suite 5: CanCertifyNoVictoryExhaustion MUST still reject IncumbentPrunes > 0 (never mislabel as unwinnable defeat).");
        }

        // =========================================================================
        // Suite 6: Zero hot-path heap allocation verification (0 B)
        // =========================================================================
        {
            HotSearchPolicy allocPolicy = new(
                initialPlayerHp: 85, initialPlayerMaxHp: 90,
                postCombatRelicHeal: new PostCombatRelicHealProfile(6, 0, 0),
                paidOptionalSlotMask: 0b0011,
                paidHealPotionSlotMask: 0b0010,
                paidSlotMinSpendCenti: [900, 1200],
                paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone, HotEconomicUpperBounds.HealKindBloodPotion],
                paidSlotHealParam: [0, 20]);
            HotRouteKey allocWin = MakeCleanWinKey(-200, 0, projectedBattleHpLost: 2);
            HotFastSummary allocNode = MakeOngoingSummary(75, 90, hpLost: 15);
            HotIncumbentBound allocInc = HotIncumbentBound.None;

            // Warm up JIT
            _ = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in allocPolicy);
            _ = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in allocPolicy);
            _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(75, 90, 0, 0, 1, 0, 0, true, in allocPolicy, out _, out _);
            _ = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(75, 90, 0, 0, 1, 0, 0, 0, in allocPolicy, out _, out _);
            HotEvaluator.TryUpdateCertifiedIncumbent(ref allocInc, in allocWin, in allocPolicy);
            _ = HotEvaluator.IsPrunedByCertifiedIncumbent(in allocNode, 0, 0, 0, in allocInc, in allocPolicy, 0, allowPaidOptionalPotions: true);

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                HotTrackUpperBound z = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in allocPolicy);
                HotTrackUpperBound p = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in allocPolicy);
                _ = HotEconomicUpperBounds.CannotBeat(in z, in allocWin, in allocPolicy);
                _ = HotEconomicUpperBounds.CannotBeat(in p, in allocWin, in allocPolicy);
                _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(75, 90, 0, 0, 1, 0, 0, true, in allocPolicy, out _, out _);
                _ = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(75, 90, 0, 0, 1, 0, 0, 0, in allocPolicy, out _, out _);
                _ = HotEvaluator.IsPrunedByCertifiedIncumbent(in allocNode, 0, 0, 0, in allocInc, in allocPolicy, 0, allowPaidOptionalPotions: true);
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Check(allocAfter == 0, $"Suite 6: lower-bound hot path allocated {allocAfter} managed bytes (expected 0).");
        }
        }

        // =========================================================================
        // Suite 7: All 10 exact Astra mathematical soundness counterexample regressions + L0 guard
        // =========================================================================
        {
            static HotPassOutcome RunPassCustom(
                HotRootBundle bundle,
                in HotSearchPolicy pol,
                short[] rootPotionCosts,
                bool allowPaid,
                bool allowFree,
                bool allowForced,
                int maxPotionUses,
                int dop,
                bool disableTt = false,
                bool disableDuplicateHandPruning = false,
                bool disableCertifiedIncumbentPruning = false,
                bool disableUpperBoundEarlyStop = false,
                bool disableNoOpPotionPruning = false,
                bool disablePostVictoryTurnCap = false,
                bool allowExportZeroPaidUpperBound = true,
                bool allowExportPaidUpperBound = true,
                HotIncumbentBound? seedIncumbent = null,
                int beamWidth = 256,
                int maxCardBranchesPerNode = 64,
                int maxHandChoiceBranches = 64,
                int maxPileChoiceBranches = 64,
                bool warmupSameExpander = false,
                int maxOptionalPaidPotions = -1,
                int maxNodesForPass = 50_000)
            {
                HotEvalLookup lookup = new(bundle.Rules);
                using HotNodeArena nodes = new();
                using PackedStateArena arenaA = new();
                using PackedStateArena arenaB = new();
                PackedStateArena main = arenaA, compact = arenaB;
                using HotTranspositionTable tt = new();
                using HotBeamRetention retention = new();
                using HotParallelExpander expander = new(dop);
                HotSearchBudget budget = new(Stopwatch.StartNew(), 10_000, CancellationToken.None);
                SolverSearchProfile profile = SolverSearchProfile.Wide(beamWidth, maxNodesForPass) with
                {
                    MaxCardBranchesPerNode = maxCardBranchesPerNode,
                    MaxHandChoiceBranchesPerAction = maxHandChoiceBranches,
                    MaxPileChoiceBranchesPerAction = maxPileChoiceBranches,
                };
                if (warmupSameExpander)
                {
                    for (int warm = 0; warm < 8; warm++)
                    {
                        HotIncumbentBound warmInc = seedIncumbent ?? HotIncumbentBound.None;
                        _ = HotSearchCoordinator.RunBeamPass(
                            bundle, in pol, in lookup, rootPotionCosts, profile, budget,
                            nodes, ref main, ref compact, tt, retention, expander, null,
                            beamWidth: beamWidth, maxNodesForPass: maxNodesForPass,
                            allowPaidOptionalPotions: allowPaid,
                            allowZeroCostOptionalPotions: allowFree,
                            allowForcedPotions: allowForced,
                            maxPotionUses: maxPotionUses,
                            disableTt: disableTt,
                            evalMode: HotEvalMode.Balanced,
                            preferPotionBuckets: allowPaid,
                            ref warmInc,
                            progressCallback: null,
                            phaseLabel: "SoundnessCheckWarmup",
                            reviewedOffset: 0,
                            enableTurnBoundaryRollouts: false,
                            rolloutHorizonTurns: 0,
                            maxOptionalPaidPotions: maxOptionalPaidPotions,
                            allowExportZeroPaidUpperBound: allowExportZeroPaidUpperBound,
                            allowExportPaidUpperBound: allowExportPaidUpperBound,
                            disableDuplicateHandPruning: disableDuplicateHandPruning,
                            disableCertifiedIncumbentPruning: disableCertifiedIncumbentPruning,
                            disableUpperBoundEarlyStop: disableUpperBoundEarlyStop,
                            disableNoOpPotionPruning: disableNoOpPotionPruning,
                            disablePostVictoryTurnCap: disablePostVictoryTurnCap);
                        nodes.Reset(retainChunks: true);
                        main.Reset();
                        compact.Reset();
                        tt.ResetForNextPass();
                        expander.ClearStandPatCache();
                    }
                }
                HotIncumbentBound inc = seedIncumbent ?? HotIncumbentBound.None;
                return HotSearchCoordinator.RunBeamPass(
                    bundle, in pol, in lookup, rootPotionCosts, profile, budget,
                    nodes, ref main, ref compact, tt, retention, expander, null,
                    beamWidth: beamWidth, maxNodesForPass: maxNodesForPass,
                    allowPaidOptionalPotions: allowPaid,
                    allowZeroCostOptionalPotions: allowFree,
                    allowForcedPotions: allowForced,
                    maxPotionUses: maxPotionUses,
                    disableTt: disableTt,
                    evalMode: HotEvalMode.Balanced,
                    preferPotionBuckets: allowPaid,
                    ref inc,
                    progressCallback: null,
                    phaseLabel: "SoundnessCheck",
                    reviewedOffset: 0,
                    enableTurnBoundaryRollouts: false,
                    rolloutHorizonTurns: 0,
                    maxOptionalPaidPotions: maxOptionalPaidPotions,
                    allowExportZeroPaidUpperBound: allowExportZeroPaidUpperBound,
                    allowExportPaidUpperBound: allowExportPaidUpperBound,
                    disableDuplicateHandPruning: disableDuplicateHandPruning,
                    disableCertifiedIncumbentPruning: disableCertifiedIncumbentPruning,
                    disableUpperBoundEarlyStop: disableUpperBoundEarlyStop,
                    disableNoOpPotionPruning: disableNoOpPotionPruning,
                    disablePostVictoryTurnCap: disablePostVictoryTurnCap);
            }

            static HotRules BuildRichSyntheticRules(
                HotCardDef[] cards,
                HotCardEffectOp[] ops,
                HotPowerDef[] powers,
                HotPotionDef[] potions,
                short enemyDamage,
                PostCombatRelicHealProfile postHeal = default,
                int baseMaxEnergy = 3,
                int baseHandDraw = 3,
                HotMonsterDef[]? customMonsters = null,
                HotMonsterMachine[]? customMachines = null,
                ushort[]? unlockedPotionPool = null,
                bool hasAnyHealOrUnknown = false,
                bool hasAlchemizeSource = false,
                bool hasGrowthSource = false,
                ushort[]? combatColorlessPool = null,
                ushort[]? unlockedCharPool = null,
                ushort[]? otherCharPool = null,
                ushort[]? combatCharAttackPool = null,
                ushort[]? combatCharSkillPool = null,
                ushort[]? combatCharPowerPool = null)
            {
                HotMonsterNode hitNode = new()
                {
                    NodeId = 0, MoveId = "SYNTH_HIT", NodeKind = HotMonsterNodeKind.Move,
                    BaseDamage = enemyDamage, Repeats = 1, Attacks = enemyDamage > 0 ? [new HotMonsterAttack(enemyDamage, 1)] : [],
                    NextNode = 0, BranchTargets = [], BranchWeights = [], BranchRepeatTypes = [],
                    BranchMaxTimes = [], BranchCooldowns = [], Cooldown = 0,
                    MustPerformOnceBeforeRepeat = false, CannotRepeat = false,
                    ConditionalKind = HotMonsterConditionalKind.None, MoveEffects = [],
                };
                HotMonsterMachine machine = new()
                {
                    MonsterDefId = 1, MonsterEntry = "SYNTH_BUG", InitialNode = 0, Nodes = [hitNode],
                    NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["SYNTH_HIT"] = 0 },
                };
                HotMonsterDef monsterDef = new()
                {
                    DefId = 1, Entry = "SYNTH_BUG", TypeName = "SynthBug",
                    StateKind = HotMonsterStateKind.None, MachineIndex = 0,
                };
                HotMonsterDef[] monsters = customMonsters ?? [null!, monsterDef];
                HotMonsterMachine[] machines = customMachines ?? [machine];
                string[] enemySlotNames = new string[monsters.Length - 1];
                string[] enemyEntries = new string[monsters.Length - 1];
                Dictionary<string, ushort> monsterByEntry = new(StringComparer.Ordinal);
                bool[] supMonsters = new bool[monsters.Length];
                supMonsters[0] = true;
                for (int i = 1; i < monsters.Length; i++)
                {
                    supMonsters[i] = true;
                    enemySlotNames[i - 1] = $"E{i - 1}";
                    enemyEntries[i - 1] = monsters[i].Entry;
                    if (!string.IsNullOrEmpty(monsters[i].Entry))
                        monsterByEntry[monsters[i].Entry] = monsters[i].DefId;
                }
                byte[][] relicHooksByBit = new byte[64][];
                for (int b = 0; b < 64; b++)
                    relicHooksByBit[b] = [];

                ushort[] powerDefByPowerId = new ushort[Enum.GetValues<HotPowerId>().Length + 1];
                Dictionary<string, ushort> powerByEntry = new(StringComparer.Ordinal);
                for (int i = 1; i < powers.Length; i++)
                {
                    if (powers[i] == null) continue;
                    int pid = (int)powers[i].PowerId;
                    if ((uint)pid < (uint)powerDefByPowerId.Length)
                        powerDefByPowerId[pid] = powers[i].DefId;
                    if (!string.IsNullOrEmpty(powers[i].Entry))
                        powerByEntry[powers[i].Entry] = powers[i].DefId;
                }

                ushort[] cardDefByCardId = new ushort[(int)HotCustomCardId.Count];
                Dictionary<string, ushort> cardByEntry = new(StringComparer.Ordinal);
                bool[] supCards = new bool[cards.Length];
                supCards[0] = true;
                for (int i = 1; i < cards.Length; i++)
                {
                    supCards[i] = true;
                    if (cards[i] != null)
                    {
                        if (!string.IsNullOrEmpty(cards[i].Entry))
                            cardByEntry[cards[i].Entry] = cards[i].DefId;
                        if (cards[i].CardId != HotCustomCardId.None && (uint)(int)cards[i].CardId < (uint)cardDefByCardId.Length)
                            cardDefByCardId[(int)cards[i].CardId] = cards[i].DefId;
                    }
                }
                bool[] supPowers = new bool[powers.Length];
                Array.Fill(supPowers, true);

                return new HotRules
                {
                    Cards = cards,
                    Powers = powers,
                    Relics = [null!],
                    Potions = potions,
                    Orbs = [null!],
                    Enchantments = [null!],
                    Afflictions = [null!],
                    Monsters = monsters,
                    EffectOps = ops,
                    MonsterMachines = machines,
                    CardDefIdByCardId = cardDefByCardId,
                    PowerDefIdByPowerId = powerDefByPowerId,
                    CombatColorlessPool = combatColorlessPool ?? [],
                    CombatCharacterAttackPool = combatCharAttackPool ?? [],
                    CombatCharacterSkillPool = combatCharSkillPool ?? [],
                    CombatCharacterPowerPool = combatCharPowerPool ?? [],
                    UnlockedCharacterCardPool = unlockedCharPool ?? [],
                    OtherCharacterCardPool = otherCharPool ?? [],
                    UnlockedPotionPool = unlockedPotionPool ?? [],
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
                    BaseMaxEnergy = baseMaxEnergy,
                    BaseHandDraw = baseHandDraw,
                    EnemySlotNames = enemySlotNames,
                    EnemyMonsterEntries = enemyEntries,
                    RootPets = [],
                    RootAllyOwnerSlots = [],
                    CoverageManifest = new HotCoverageManifest
                    {
                        SupportedCardDefs = supCards,
                        SupportedPowerDefs = supPowers,
                        SupportedRelicDefs = [true],
                        SupportedMonsterDefs = supMonsters,
                        IsRootFullySupported = true,
                        UnsupportedReasons = [],
                    },
                    CardDefIdByEntry = cardByEntry,
                    PowerDefIdByEntry = powerByEntry,
                    RelicDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal),
                    MonsterDefIdByEntry = monsterByEntry,
                    HasAnyHealOrUnknownGeneration = hasAnyHealOrUnknown,
                    HasNonPotionHealOrUnknownGeneration = hasAnyHealOrUnknown,
                    HasNonDeathSaveHealOrUnknown = hasAnyHealOrUnknown,
                    HasNonPotionNonDeathSaveHealOrUnknown = hasAnyHealOrUnknown,
                    HasNonPotionNonDeathSaveHeal = hasAlchemizeSource,
                    HasAlchemizeSource = hasAlchemizeSource,
                    HasGrowthSource = hasGrowthSource,
                    PostCombatRelicUnconditionalHeal = postHeal.UnconditionalHeal,
                    PostCombatRelicWoundedHeal = postHeal.WoundedHeal,
                    PostCombatRelicWoundedHpPercent = postHeal.WoundedHpPercent,
                };
            }

            static CombatHotState MakeBaseState(int playerHp, int playerMaxHp, int enemyHp, int energy = 3, byte potionSlots = 0)
            {
                CombatHotState st = default;
                st.CombatFlags = HotCombatFlags.IsInProgress;
                st.CurrentSide = HotCombatSide.Player;
                st.PlayerPhase = (byte)PlayerTurnPhase.Play;
                st.RoundNumber = 1;
                st.PlayerTurnNumber = 1;
                st.Energy = energy;
                st.Counters[(int)HotCounterSlot.BaseMaxEnergy] = energy;
                st.Counters[(int)HotCounterSlot.BaseHandDraw] = 3;
                st.MaxHandSize = 10;
                st.NextCardUid = 50;
                st.PotionSlotCount = potionSlots;
                st.Player = new HotCreature
                {
                    CombatId = 1, CurrentHp = playerHp, MaxHp = playerMaxHp,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster | HotCreatureFlags.IsPlayer,
                    SlotIdx = 0,
                };
                st.EnemyCount = 1;
                st.RosterCount = 1;
                st.ActiveEnemyRoster[0] = 0;
                st.Enemies[0] = new HotEnemy
                {
                    Vital = new HotCreature
                    {
                        CombatId = 10, CurrentHp = enemyHp, MaxHp = enemyHp,
                        Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                        SlotIdx = 3,
                    },
                    MonsterDefId = 1,
                    CurrentMoveNode = 0,
                    Flags = HotEnemyFlags.Awake,
                };
                return st;
            }

            static HotCardDef MakeTestCard(
                ushort defId,
                string entry,
                CardType type,
                TargetType target,
                sbyte cost = 1,
                short damage = 0,
                short block = 0,
                short magic = 0,
                byte hits = 1,
                int opStart = 0,
                byte opCount = 0,
                HotCustomCardId cardId = HotCustomCardId.None,
                bool canHeal = false,
                bool canGenerateUnknown = false,
                HotCardKeywordMask baseKeywords = HotCardKeywordMask.None,
                bool canReturnFromExhaust = false,
                sbyte baseStarCost = -1,
                CardRarity rarity = CardRarity.Common) => new()
            {
                DefId = defId,
                CanonicalDefId = defId,
                CardId = cardId,
                Entry = entry,
                Type = type,
                Rarity = rarity,
                Target = target,
                BaseCost = cost,
                UpgradedCost = cost,
                BaseStarCost = baseStarCost,
                BaseKeywords = (byte)baseKeywords,
                BaseDamage = damage,
                UpgradedDamage = damage,
                BaseBlock = block,
                UpgradedBlock = block,
                BaseMagic = magic,
                UpgradedMagic = magic,
                BaseHits = hits,
                UpgradedHits = hits,
                HookMask = HotHookMask.None,
                CanHealPlayer = canHeal,
                CanGenerateUnknown = canGenerateUnknown,
                CanReturnFromExhaust = canReturnFromExhaust,
                SetupWeight = 0,
                OpStart = opStart,
                OpCount = opCount,
                CalcVarKind = 0,
                CustomHandlerId = (ushort)cardId,
                OrderedVarNames = [],
                BaseVarValues = [],
                UpgradedVarValues = [],
                IsAllowedInBlitz = true,
            };

            static HotPotionDef MakeTestPotion(
                ushort defId,
                HotCustomPotionId potionId,
                string entry,
                PotionRarity rarity,
                TargetType target,
                short primaryValue = 0,
                bool canHeal = false,
                bool canGenerateUnknown = false) => new()
            {
                DefId = defId,
                PotionId = potionId,
                CustomPotionId = potionId,
                Entry = entry,
                Rarity = rarity,
                Target = target,
                PrimaryValue = primaryValue,
                CanHealPlayer = canHeal,
                CanGenerateUnknown = canGenerateUnknown,
                IsCombatUsable = true,
            };

            static SearchPolicySnapshot MakeCoordinatorTestPolicy(
                SolverPotionPolicy potionPolicy = SolverPotionPolicy.Smart,
                bool ignoreLongTermRewards = false,
                int dop = 1) => new(
                    Profile: SolverSearchProfile.Default,
                    PotionPolicy: potionPolicy,
                    PotionStrategy: new PotionStrategySnapshot(potionPolicy, []),
                    DetailedDiagnostics: false,
                    VerifyIncrementalSearch: false,
                    FixedBudget: false,
                    MeasurePhasePerformance: false,
                    MaxDegreeOfParallelism: dop,
                    BudgetOverrideMilliseconds: 10_000,
                    IncludeTurnSetup: false,
                    TheftPolicy: null,
                    ActTransitionBossHpStrategy: BossHpStrategy.MinimizeHpLoss,
                    FinalBossHpStrategy: BossHpStrategy.MinimizeHpLoss,
                    AcceptableBattleHpLoss: 0,
                    Diagnostics: new SearchDiagnosticsSink(static _ => { }, static _ => { }))
                {
                    AdaptiveEscalationEnabled = true,
                    EnableAnytimePortfolio = false,
                    EnableTurnBoundaryRollouts = false,
                    IgnoreLongTermRewards = ignoreLongTermRewards,
                };

            RunSuite7CorePartA();
            RunSuite7CorePartB(
                out HotRootBundle fleeingMinionBundle,
                out HotSearchPolicy fleeingMinionPol,
                out HotRootBundle rockCoordBundle,
                out HotSearchPolicy rockCoordPol,
                out HotRootBundle burstAlchBundle,
                out HotSearchPolicy burstAlchPol,
                out HotRootBundle gaHorizonBundle,
                out HotSearchPolicy gaHorizonPol);
            RunSuite7Opt2(
                out HotRootBundle opt2NarrowBeamBundle,
                out HotSearchPolicy opt2NarrowBeamPol,
                out HotRootBundle opt2BranchTruncBundle,
                out HotSearchPolicy opt2BranchTruncPol);
            RunSuite7Opt3();
            RunSuite7Opt4(
                out HotRootBundle forcedHighDmgBundle,
                out HotSearchPolicy forcedHighDmgPol,
                out HotRootBundle paidBlockPotBundle,
                out HotSearchPolicy paidBlockPotPol);
            RunSuite7Rc109Astra3P1();
            RunSuite7Opt1(
                out HotRootBundle quasarOracleBundle,
                out HotSearchPolicy quasarOraclePol,
                out HotRootBundle eidolonOracleBundle,
                out HotSearchPolicy eidolonOraclePol);
            RunSuite8(
                fleeingMinionBundle, in fleeingMinionPol,
                rockCoordBundle, in rockCoordPol,
                burstAlchBundle, in burstAlchPol,
                gaHorizonBundle, in gaHorizonPol,
                opt2NarrowBeamBundle, in opt2NarrowBeamPol,
                opt2BranchTruncBundle, in opt2BranchTruncPol,
                forcedHighDmgBundle, in forcedHighDmgPol,
                paidBlockPotBundle, in paidBlockPotPol,
                quasarOracleBundle, in quasarOraclePol,
                eidolonOracleBundle, in eidolonOraclePol);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7CorePartA()
            {
            // ---- P0-1: Strict no-potion pass MUST NOT export global zeroPaid ceiling when POTION_SHAPED_ROCK is held ----
            {
                HotSearchPolicy origRockPol = new(
                    initialPlayerHp: 80, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    zeroCostOptionalPotionCount: 1);
                Check(!HotSearchCoordinator.DoesPassCoverGlobalZeroPaidTrack(
                        in origRockPol, allowFree: false, allowForced: false, maxPotionUses: 0,
                        isRestrictedPass: false, hasCheckpointSeed: false),
                    "Suite 7 (P0-1): strict maxPotionUses=0 pass MUST NOT cover global ZeroPaid when root holds POTION_SHAPED_ROCK.");
                Check(HotSearchCoordinator.DoesPassCoverGlobalZeroPaidTrack(
                        in origRockPol, allowFree: true, allowForced: false, maxPotionUses: -1,
                        isRestrictedPass: false, hasCheckpointSeed: false),
                    "Suite 7 (P0-1): allowFree=true pass with maxPotionUses=-1 DOES cover global ZeroPaid.");

                // End-to-end: 15 HP enemy attacking for 6; cards deal only 6 dmg/turn, POTION_SHAPED_ROCK deals 15 dmg (0 carry cost).
                HotCardEffectOp[] ops = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef s1 = MakeTestCard(1, "S1", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotPotionDef rockDef = MakeTestPotion(1, HotCustomPotionId.PotionShapedRock, "POTION_SHAPED_ROCK", PotionRarity.Token, TargetType.AnyEnemy, primaryValue: 15);
                HotRules rockRules = BuildRichSyntheticRules([null!, s1], ops, [null!], [null!, rockDef], enemyDamage: 6, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState rockState = MakeBaseState(80, 90, enemyHp: 15, energy: 1, potionSlots: 1);
                rockState.Potions[0] = 1;
                HotPiles.AddCard(ref rockState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref rockState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref rockState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

                HotSearchPolicy strictMemberPol = new(80, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled);
                HotPassOutcome strictPass = RunPassCustom(
                    new HotRootBundle(rockRules, rockState, null), in strictMemberPol, [0],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    allowExportZeroPaidUpperBound: false, allowExportPaidUpperBound: false);
                Check(!strictPass.ProvableZeroPaidUpperBound.IsBounded,
                    "Suite 7 (P0-1): strict 0-potion pass with root rock MUST NOT export a finite global ZeroPaid upper bound.");

                HotPassOutcome freePass = RunPassCustom(
                    new HotRootBundle(rockRules, rockState, null), in origRockPol, [0],
                    allowPaid: false, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1);
                Check(freePass.HasVictory && freePass.BestKey.ProjectedBattleHpLost == 0 && freePass.BestKey.OptionalPaidPotionCount == 0,
                    $"Suite 7 (P0-1): ZeroPaid pass with rock MUST find 0-dmg Turn-1 win, got won={freePass.HasVictory}, hpLost={freePass.BestKey.ProjectedBattleHpLost}.");
            }

            // ---- P0-2: Active RegenPower stacks after drinking 5-stack RegenPotion MUST keep node bound unbounded ----
            {
                HotSearchPolicy regenPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [2200],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindRegenPotion],
                    paidSlotHealParam: [5],
                    regenPowerDefId: 1);

                // Before use: bounded, includes 5+4+3+2+1 = 15 HP -> V = +1500 - 2200 = -700, H = +1500
                HotTrackUpperBound regenStaticPaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in regenPol);
                Check(regenStaticPaid.IsBounded && regenStaticPaid.MaxValueCenti == -700 && regenStaticPaid.MaxNetHpDeltaCenti == 1500,
                    $"Suite 7 (P0-2): expected pre-use Regen static Paid ceiling (-700,1500), got ({regenStaticPaid.IsBounded},{regenStaticPaid.MaxValueCenti},{regenStaticPaid.MaxNetHpDeltaCenti}).");

                // Immediately after drinking RegenPotion (slot 0 consumed):
                // - Uninspected live Regen stacks (activeRegenStacks: -1) or ModifyHealAmount hook MUST stay unbounded!
                // - Inspected live Regen stacks (activeRegenStacks: 5, !HasModifyHealAmountHook) compute exact joint T(5)=15 -> (-700, +1500), NEVER -2200!
                bool boundedWithActive5 = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, 0, 1, potionMask: 0b0001, currentNetPotionCostCenti: 2200,
                    allowPaidOptionalPotions: true, in regenPol, out long vActive5, out int hActive5, activeRegenStacks: 5);
                bool boundedDefaultUninspected = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, 0, 1, potionMask: 0b0001, currentNetPotionCostCenti: 2200,
                    allowPaidOptionalPotions: true, in regenPol, out _, out _);
                bool paidBoundedWithActive5 = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    60, 90, 0, 0, 1, potionMask: 0b0001, optionalPaidPotionCount: 1, currentNetPotionCostCenti: 2200,
                    in regenPol, out long vpActive5, out int hpActive5, activeRegenStacks: 5);
                HotSearchPolicy regenModHookPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    hasModifyHealAmountHook: true,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [2200],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindRegenPotion],
                    paidSlotHealParam: [5],
                    regenPowerDefId: 1);
                bool boundedModHook = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, 0, 1, potionMask: 0b0001, currentNetPotionCostCenti: 2200,
                    allowPaidOptionalPotions: true, in regenModHookPol, out _, out _, activeRegenStacks: 5);
                Check(!boundedDefaultUninspected && !boundedModHook
                    && boundedWithActive5 && vActive5 == -700 && hActive5 == 1500
                    && paidBoundedWithActive5 && vpActive5 == -700 && hpActive5 == 1500,
                    $"Suite 7 (P0-2): uninspected/hook-modified Regen MUST stay unbounded while inspected activeRegen=5 computes exact (-700,+1500), got uninsp={boundedDefaultUninspected}, hook={boundedModHook}, active5=({boundedWithActive5},{vActive5},{hActive5}), paid5=({paidBoundedWithActive5},{vpActive5},{hpActive5}).");

                // Incumbent at V = -1000 MUST NOT prune post-RegenPotion node (reachable V = -700 > -1000),
                // whereas incumbent at V = -500 CAN soundly prune (-700 < -500)!
                HotIncumbentBound incMinus1000 = HotIncumbentBound.None;
                HotRouteKey winMinus1000 = MakeCleanWinKey(-1000, 0, projectedBattleHpLost: 10);
                Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus1000, in winMinus1000, in regenPol),
                    "Suite 7 (P0-2): incumbent -1000 must register.");
                HotFastSummary postRegenSummary = MakeOngoingSummary(60, 90, hpLost: 0, activeRegenStacks: 5);
                Check(!HotEvaluator.IsPrunedByCertifiedIncumbent(
                        in postRegenSummary, optionalPaidCount: 1, explicitPotionCount: 1, netPotionCostCenti: 2200,
                        in incMinus1000, in regenPol, currentPotionMask: 0b0001, allowPaidOptionalPotions: true),
                    "Suite 7 (P0-2): incumbent V=-1000 MUST NOT prune post-RegenPotion continuation with 5 live Regen stacks.");
                HotIncumbentBound incMinus500 = HotIncumbentBound.None;
                HotRouteKey winMinus500 = MakeCleanWinKey(-500, 0, projectedBattleHpLost: 5);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus500, in winMinus500, in regenPol);
                Check(HotEvaluator.IsPrunedByCertifiedIncumbent(
                        in postRegenSummary, optionalPaidCount: 1, explicitPotionCount: 1, netPotionCostCenti: 2200,
                        in incMinus500, in regenPol, currentPotionMask: 0b0001, allowPaidOptionalPotions: true),
                    "Suite 7 (P0-2): incumbent V=-500 MUST soundly prune post-RegenPotion continuation capped at V=-700.");
            }

            // ---- P0-3: Consumed EntropicBrew on full belt + surviving generated 9-HP potion MUST stay unbounded ----
            {
                HotSearchPolicy brewPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0001,
                    paidEntropicBrewSlotMask: 0b0001,
                    paidUnknownGenSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [1800],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0]);

                // After drinking Brew (cost 1800) and rolling a 9-HP potion into slot 0 (full belt again, credit=9 -> V=-900, H=+900):
                bool brewNodeBounded = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, potionInventoryCreditHp: 9, emptyPotionSlots: 0, potionMask: 0b0001,
                    currentNetPotionCostCenti: 1800, allowPaidOptionalPotions: true, in brewPol, out _, out _,
                    activeRegenStacks: 0, combatGeneratedPotionMask: 0b0001, isVictory: false);
                bool brewConsumedEmptyBounded = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, potionInventoryCreditHp: 0, emptyPotionSlots: 1, potionMask: 0b0001,
                    currentNetPotionCostCenti: 1800, allowPaidOptionalPotions: true, in brewPol, out _, out _,
                    activeRegenStacks: 0, combatGeneratedPotionMask: 0, isVictory: false);
                bool brewPaidTrackBounded = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    60, 90, 0, potionInventoryCreditHp: 9, emptyPotionSlots: 0, potionMask: 0b0001,
                    optionalPaidPotionCount: 1, currentNetPotionCostCenti: 1800, in brewPol, out _, out _,
                    activeRegenStacks: 0, combatGeneratedPotionMask: 0b0001, isVictory: false);
                Check(!brewNodeBounded && !brewConsumedEmptyBounded && !brewPaidTrackBounded,
                    "Suite 7 (P0-3): consumed EntropicBrew / surviving generated potion descendants MUST remain unbounded.");
            }

            // ---- P0-4: End-to-end BurningBlood two-route fight (1-dmg win found at depth 0 MUST NOT stop before 0-dmg win at depth 1) ----
            {
                // Card 1 ("RECKLESS_KILL"): 1 cost, deals 10 dmg AND deals 1 self-HP loss -> wins Turn 1 at depth 0 with 1 raw HP lost (BurningBlood heals 89+6=90 -> V=0,H=0).
                // Card 2 ("CLEAN_PREP"): 1 cost, gains 1 block; Card 3 ("CLEAN_KILL"): 1 cost, deals 10 dmg -> wins Turn 1 at depth 1? Even simpler:
                // Use 2 cards: Card 1 ("SELF_PING_KILL", cost 1: LoseHp 1 + Attack 10) wins in 1 action (depth 0, 1 raw HP loss);
                // Card 2 ("CLEAN_SETUP", cost 1: Attack 5) + Card 3 ("CLEAN_FINISH", cost 1: Attack 5) wins in 2 actions (depth 1, 0 raw HP loss)!
                HotCardEffectOp[] bbOps =
                [
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.LiteralAmount, arg0: 1),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                ];
                HotCardDef selfPingKill = MakeTestCard(1, "SELF_PING_KILL", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 2);
                HotCardDef cleanHitA = MakeTestCard(2, "CLEAN_HIT_A", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 2, opCount: 1);
                HotCardDef cleanHitB = MakeTestCard(3, "CLEAN_HIT_B", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 2, opCount: 1);
                PostCombatRelicHealProfile bb6 = new(6, 0, 0);
                HotRules bbRules = BuildRichSyntheticRules([null!, selfPingKill, cleanHitA, cleanHitB], bbOps, [null!], [null!], enemyDamage: 0, postHeal: bb6, baseMaxEnergy: 2);
                CombatHotState bbState = MakeBaseState(90, 90, enemyHp: 10, energy: 2);
                HotPiles.AddCard(ref bbState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref bbState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref bbState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2);
                HotSearchPolicy bbPol = new(90, 90, postCombatRelicHeal: bb6, effectivePotionPolicy: SolverPotionPolicy.Disabled, canStopAtHpTarget: true);
                HotPassOutcome bbOut = RunPassCustom(
                    new HotRootBundle(bbRules, bbState, null), in bbPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1);
                Check(bbOut.HasVictory && bbOut.BestKey.ProjectedBattleHpLost == 0 && bbOut.BestKey.NetPersistentHpDeltaCenti == 0,
                    $"Suite 7 (P0-4): BurningBlood fight MUST NOT stop after depth-0 1-dmg win; expected 0 raw HP loss, got won={bbOut.HasVictory}, hpLost={bbOut.BestKey.ProjectedBattleHpLost}.");
            }

            // ---- P0-5: Setup / Stand-Pat continuation permission vs current-step enumeration (60/90 -> 56/90 + 9-HP FruitJuice) ----
            {
                HotSearchPolicy fjSetupPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidFruitJuiceSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice],
                    paidSlotHealParam: [5]);

                HotWaveExpansionConfig setupCfg = new(
                    allowPaidOptionalPotions: false,
                    allowZeroCostOptionalPotions: false,
                    allowForcedPotions: false,
                    maxPotionUses: -1,
                    maxCardBranchesPerNode: 16,
                    maxHandChoiceBranches: 64,
                    maxPileChoiceBranches: 64,
                    allowEndTurn: false,
                    allowPaidOptionalPotionsInContinuation: true);
                Check(!setupCfg.AllowPaidOptionalPotions && setupCfg.AllowPaidOptionalPotionsInContinuation,
                    "Suite 7 (P0-5): setup config MUST distinguish AllowPaidOptionalPotions=false from AllowPaidOptionalPotionsInContinuation=true.");

                // Post-setup node at 56/90 against -300 incumbent: with continuation permission (true), U_V = -400 + (1500 - 900) = +200 > -300 (NOT pruned!).
                bool boundedCont = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    56, 90, 0, 0, 1, 0, 0, setupCfg.AllowPaidOptionalPotionsInContinuation, in fjSetupPol,
                    out long uvCont, out _);
                bool boundedWrong = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    56, 90, 0, 0, 1, 0, 0, setupCfg.AllowPaidOptionalPotions, in fjSetupPol,
                    out long uvWrong, out _);
                Check(boundedCont && uvCont == 200 && boundedWrong && uvWrong == -400,
                    $"Suite 7 (P0-5): expected U_V=+200 with continuation paid permission vs -400 without, got ({uvCont},{uvWrong}).");

                HotIncumbentBound incMinus300 = HotIncumbentBound.None;
                HotRouteKey winMinus300 = MakeCleanWinKey(-300, 0, projectedBattleHpLost: 3);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus300, in winMinus300, in fjSetupPol);
                HotFastSummary postSetup56 = MakeOngoingSummary(56, 90, hpLost: 4);
                Check(!HotEvaluator.IsPrunedByCertifiedIncumbent(
                        in postSetup56, 0, 0, 0, in incMinus300, in fjSetupPol, 0, setupCfg.AllowPaidOptionalPotionsInContinuation),
                    "Suite 7 (P0-5): post-setup 56/90 node with 9-HP FruitJuice MUST NOT be pruned by -300 incumbent in a paid pass.");
            }

            // ---- P1-6: No-op potion filter retains Fortifier on full belt + 9-HP drop AND under RequireAtLeastOne ----
            {
                HotPotionDef fortDef = MakeTestPotion(1, HotCustomPotionId.Fortifier, "FORTIFIER", PotionRarity.Uncommon, TargetType.Self);
                CombatHotState fullBeltState = MakeBaseState(90, 90, enemyHp: 6, energy: 1, potionSlots: 1);
                fullBeltState.Potions[0] = 1; // full belt, 0 Block!
                HotSearchPolicy fullBeltDropPol = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0]);
                Check(!HotPotionPolicy.IsProvableNoOpPotionUse(in fullBeltState, fortDef, isForced: false, in fullBeltDropPol, rules: null, currentExplicitPotionCount: 0),
                    "Suite 7 (P1-6): Fortifier at 0 Block on full belt with 9-HP drop MUST be retained (achieves (0,+900) > (0,0)).");

                CombatHotState nonFullState = MakeBaseState(90, 90, enemyHp: 6, energy: 1, potionSlots: 2);
                nonFullState.Potions[0] = 1; // slot 1 empty
                HotSearchPolicy reqOnePol = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                    emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0]);
                Check(!HotPotionPolicy.IsProvableNoOpPotionUse(in nonFullState, fortDef, isForced: false, in reqOnePol, rules: null, currentExplicitPotionCount: 0),
                    "Suite 7 (P1-6): Fortifier at 0 Block MUST be retained while RequireAtLeastOne is unsatisfied.");

                HotSearchPolicy smartNonFullPol = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0]);
                Check(HotPotionPolicy.IsProvableNoOpPotionUse(in nonFullState, fortDef, isForced: false, in smartNonFullPol, rules: null, currentExplicitPotionCount: 0),
                    "Suite 7 (P1-6): Fortifier at 0 Block on non-full belt without drop/hard-req/relics is filtered and tracked via NoOpPotionsPruned.");
            }

            // ---- P1-7: [Cinder, Hand of Greed, Cinder] with NextInt(2)==0 -> DuplicateCardsPruned invalidates certificates ----
            {
                HotCardDef cinderDef = MakeTestCard(1, "CINDER", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 12, cardId: HotCustomCardId.Cinder);
                HotCardDef hogDef = MakeTestCard(2, "HAND_OF_GREED", CardType.Attack, TargetType.AnyEnemy, cost: 2, damage: 20, magic: 20, cardId: HotCustomCardId.HandOfGreed);
                HotRules cinderRules = BuildRichSyntheticRules([null!, cinderDef, hogDef], [], [null!], [null!], enemyDamage: 100, baseMaxEnergy: 3, baseHandDraw: 3);
                CombatHotState cinderState = MakeBaseState(50, 90, enemyHp: 25, energy: 3);
                // Find deterministic CombatCardSelection seed where NextInt(2) == 0 (left Cinder exhausts HandOfGreed; right Cinder exhausts left Cinder!)
                ulong chosenSeed = 1;
                for (ulong s0 = 1; s0 < 10_000; s0++)
                {
                    HotRngState probeRng = new() { S0 = s0, S1 = 0x9E3779B97F4A7C15UL, S2 = 0xBF58476D1CE4E5B9UL, S3 = 0x94D049BB133111EBUL };
                    if (HotRng.NextInt(ref probeRng, 2) == 0)
                    {
                        chosenSeed = s0;
                        break;
                    }
                }
                cinderState.Rng[(int)HotRngStream.CombatCardSelection] = new HotRngState { S0 = chosenSeed, S1 = 0x9E3779B97F4A7C15UL, S2 = 0xBF58476D1CE4E5B9UL, S3 = 0x94D049BB133111EBUL };
                HotPiles.AddCard(ref cinderState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref cinderState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref cinderState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2);

                HotSearchPolicy cinderPol = new(50, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled, ignoreLongTermRewards: true);
                HotRootBundle cinderBundle = new(cinderRules, cinderState, null);
                HotPassOutcome dupOn = RunPassCustom(cinderBundle, in cinderPol, [], false, false, false, 0, dop: 1, disableDuplicateHandPruning: false);
                HotPassOutcome dupOff = RunPassCustom(cinderBundle, in cinderPol, [], false, false, false, 0, dop: 1, disableDuplicateHandPruning: true);
                Check(dupOn.Stats.DuplicateCardsPruned > 0
                    && !dupOn.WasLosslesslyExhausted
                    && !dupOn.IsNoVictoryExhausted
                    && dupOn.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (P1-7): [Cinder, HandOfGreed, Cinder] with DuplicateCardsPruned={dupOn.Stats.DuplicateCardsPruned} MUST invalidate exhaustion/no-victory/CertifiedCompletion certificates (got stop={dupOn.StopReason}, exh={dupOn.WasLosslesslyExhausted}, noWin={dupOn.IsNoVictoryExhausted}).");
                Check(dupOff.HasVictory && dupOff.BestKey.ProjectedBattleHpLost == 0,
                    $"Suite 7 (P1-7): expanding right Cinder MUST preserve HandOfGreed and win Turn 1 (got won={dupOff.HasVictory}).");
            }

            // ---- P1-8: Growth upside (0-weight GeneticAlgorithm & multi-kill HandOfGreed) ----
            {
                HotCardDef gaDef = MakeTestCard(1, "GENETIC_ALGORITHM", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.GeneticAlgorithm);
                CombatHotState gaHot = default;
                HotPiles.AddCard(ref gaHot, new HotCard { CardDefId = 1, CardUid = 1, Flags = HotCardFlags.HasDeckVersion }, HotPileKind.Hand, 0);
                HotRootBuilder.ComputeHealAndUnknownFlags(
                    in gaHot, null, [null!, gaDef], [null!], [null!], [], [null!], [],
                    out _, out _, out _, out _, out _, out bool hasAlchGa, out bool hasGrowthGa);
                Check(!hasAlchGa && hasGrowthGa,
                    "Suite 7 (P1-8): deck GeneticAlgorithm MUST set HasGrowthSource=true.");

                HotSearchPolicy gaZeroWeightPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    ignoreLongTermRewards: false,
                    paidOptionalSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0],
                    hasPotentialGrowthUpside: true);
                Check(!HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in gaZeroWeightPol).IsBounded
                    && !HotEconomicUpperBounds.ComputeStaticPaidCeiling(in gaZeroWeightPol).IsBounded
                    && !HotEconomicUpperBounds.CanComputeNodeUpperBound(in gaZeroWeightPol, allowPaidOptionalPotions: false)
                    && !HotEconomicUpperBounds.CanComputeNodeUpperBound(in gaZeroWeightPol, allowPaidOptionalPotions: true),
                    "Suite 7 (P1-8): 0-weight GeneticAlgorithm with IgnoreLongTermRewards=false MUST leave L1/L2/L3 bounds Unbounded.");

                // L3 MUST NOT prune equal-(V,H) or hurt branches while unquantified growth upside exists!
                HotIncumbentBound gaInc = HotIncumbentBound.None;
                HotRouteKey turn1Win = MakeCleanWinKey(0, 0, projectedBattleHpLost: 0, endTurn: 1);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref gaInc, in turn1Win, in gaZeroWeightPol);
                HotFastSummary turn2EqualNode = MakeOngoingSummary(90, 90, hpLost: 0, turn: 2);
                HotFastSummary turn2HurtNode = MakeOngoingSummary(85, 90, hpLost: 5, turn: 2);
                Check(!gaInc.HasCertifiedOverallBound
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in turn2EqualNode, 0, 0, 0, in gaInc, in gaZeroWeightPol, 0, allowPaidOptionalPotions: false)
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in turn2HurtNode, 0, 0, 0, in gaInc, in gaZeroWeightPol, 0, allowPaidOptionalPotions: false),
                    "Suite 7 (P1-8): L3 MUST NOT register HP bound or prune Turn-2 nodes while GeneticAlgorithm/HandOfGreed growth upside exists.");
                // Once IgnoreLongTermRewards=true (no growth upside), strict V loss (-500 < 0) prunes cleanly!
                HotSearchPolicy gaIgnoredPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    ignoreLongTermRewards: true,
                    hasPotentialGrowthUpside: false);
                HotIncumbentBound gaIgnoredInc = HotIncumbentBound.None;
                Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref gaIgnoredInc, in turn1Win, in gaIgnoredPol)
                    && gaIgnoredInc.HasCertifiedOverallBound
                    && HotEvaluator.IsPrunedByCertifiedIncumbent(in turn2HurtNode, 0, 0, 0, in gaIgnoredInc, in gaIgnoredPol, 0, allowPaidOptionalPotions: false),
                    "Suite 7 (P1-8): when IgnoreLongTermRewards=true (no growth upside), strict V loss (-500 < 0) prunes safely.");
            }

            // ---- P1-9: FruitJuice removing MaxHP-loss penalty when IgnoreLongTermRewards == true ----
            {
                HotSearchPolicy fjDeficitPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    ignoreLongTermRewards: true,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidFruitJuiceSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice],
                    paidSlotHealParam: [5]);

                // At 60/85 (5 MaxHP lost), spending 9-HP FruitJuice(+5) ends at 65/90 -> H=+500, V=-400!
                bool okNode = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 85, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in fjDeficitPol,
                    out long uvNode, out int uhNode);
                bool okPaid = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    60, 85, 0, 0, 1, 0, 0, 0, in fjDeficitPol,
                    out long uvPaid, out int uhPaid);
                Check(okNode && uvNode == -400 && uhNode == 500
                    && okPaid && uvPaid == -400 && uhPaid == 500,
                    $"Suite 7 (P1-9): 60/85 with 9-HP FruitJuice and IgnoreLongTermRewards=true MUST bound at (-400,+500) in both helpers, got node=({okNode},{uvNode},{uhNode}) paid=({okPaid},{uvPaid},{uhPaid}).");
            }

            // ---- P2-10: Intermediate int overflow protection (1 / 30,000,000 + 20% BloodPotion cost 9 -> +599,999,100) ----
            {
                HotSearchPolicy hugeHpPol = new(
                    initialPlayerHp: 1, initialPlayerMaxHp: 30_000_000,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindBloodPotion],
                    paidSlotHealParam: [20]);
                HotTrackUpperBound hugePaid = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in hugeHpPol);
                bool hugeNodeOk = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    1, 30_000_000, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in hugeHpPol,
                    out long hugeNodeV, out int hugeNodeH);
                Check(hugePaid.IsBounded && hugePaid.MaxValueCenti == 599_999_100L && hugePaid.MaxNetHpDeltaCenti == 600_000_000
                    && hugeNodeOk && hugeNodeV == 599_999_100L && hugeNodeH == 600_000_000,
                    $"Suite 7 (P2-10): 1/30M + 20% BloodPotion(9) MUST return exact (+599999100,+600000000), got static=({hugePaid.IsBounded},{hugePaid.MaxValueCenti},{hugePaid.MaxNetHpDeltaCenti}) node=({hugeNodeOk},{hugeNodeV},{hugeNodeH}).");

                // Overflow beyond int certificate range (1 / 100,000,000 + 50% Ambergris -> 5,000,000,000 > int.MaxValue) MUST return Unbounded!
                HotSearchPolicy overflowHpPol = new(
                    initialPlayerHp: 1, initialPlayerMaxHp: 100_000_000,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindAmbergris],
                    paidSlotHealParam: [50]);
                Check(!HotEconomicUpperBounds.ComputeStaticPaidCeiling(in overflowHpPol).IsBounded
                    && !HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        1, 100_000_000, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in overflowHpPol, out _, out _),
                    "Suite 7 (P2-10): bound exceeding int certificate range MUST return Unbounded (never wrap negative).");
            }

            // ---- L0 Consistency Guard: Detached / HistoryCourse Alchemize MUST never classify Paid track as Dead ----
            {
                HotCardDef alchDef = MakeTestCard(1, "ALCHEMIZE", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.Alchemize, canGenerateUnknown: true);
                CombatHotState emptyHot = default;
                HotColdSidecar detachedAlch = new(DetachedCards: [new HotCard { CardDefId = 1, CardUid = 1 }]);
                HotRootBuilder.ComputeHealAndUnknownFlags(
                    in emptyHot, detachedAlch, [null!, alchDef], [null!], [null!], [], [null!], [],
                    out _, out _, out _, out bool fNonPotNonDsDet, out _, out bool fAlchDet, out bool fGrowthDet);
                Check(fNonPotNonDsDet && fAlchDet && fGrowthDet,
                    "Suite 7 (L0 Guard): DetachedCards Alchemize MUST set HasAlchemizeSource & HasGrowthSource.");

                CombatHotState hcAlch = default;
                hcAlch.CombatFlags |= HotCombatFlags.HasHistoryCourseCard;
                hcAlch.HistoryCourseCard = new HotCard { CardDefId = 1, CardUid = 2 };
                HotRootBuilder.ComputeHealAndUnknownFlags(
                    in hcAlch, null, [null!, alchDef], [null!], [null!], [], [null!], [],
                    out _, out _, out _, out bool fNonPotNonDsHc, out _, out bool fAlchHc, out bool fGrowthHc);
                Check(fNonPotNonDsHc && fAlchHc && fGrowthHc,
                    "Suite 7 (L0 Guard): HistoryCourseCard Alchemize MUST set HasAlchemizeSource & HasGrowthSource.");

                HotSearchPolicy unknownNoPaidPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    hasNonDeathSaveHealOrUnknown: true,
                    hasNonPotionNonDeathSaveHealOrUnknown: true,
                    hasAlchemizeInDeck: false,
                    hasSozu: false,
                    paidOptionalSlotMask: 0);
                Check(!HotEconomicUpperBounds.ComputeStaticPaidCeiling(in unknownNoPaidPol).IsBounded,
                    "Suite 7 (L0 Guard): Paid track with 0 paid slots and non-Sozu unknown generation MUST return Unbounded (never Dead).");
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7CorePartB(
                out HotRootBundle fleeingMinionBundle,
                out HotSearchPolicy fleeingMinionPol,
                out HotRootBundle rockCoordBundle,
                out HotSearchPolicy rockCoordPol,
                out HotRootBundle burstAlchBundle,
                out HotSearchPolicy burstAlchPol,
                out HotRootBundle gaHorizonBundle,
                out HotSearchPolicy gaHorizonPol)
            {
            // ---- R2-1 (P0): CannotBeat MUST compare EnemyHp (Step 10) before Score (fleeing primary + surviving minion) ----
            {
                HotSearchPolicy enemyHpPol = new(90, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled, canStopAtHpTarget: true);
                HotTrackUpperBound zeroCeil = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in enemyHpPol);
                HotRouteKey winEnemyHp10 = MakeCleanWinKey(0, 0, projectedBattleHpLost: 0, endTurn: 1) with { EnemyHp = 10 };
                HotRouteKey winEnemyHp0 = MakeCleanWinKey(0, 0, projectedBattleHpLost: 0, endTurn: 1) with { EnemyHp = 0 };
                Check(!HotEconomicUpperBounds.CannotBeat(in zeroCeil, in winEnemyHp10, in enemyHpPol, allowScoreTie: true)
                    && !HotEconomicUpperBounds.CannotBeat(in zeroCeil, in winEnemyHp10, in enemyHpPol, allowScoreTie: false)
                    && !HotEconomicUpperBounds.MeetsStaticZeroPaidCeiling(in winEnemyHp10, in enemyHpPol),
                    "Suite 7 (R2-1): CannotBeat / MeetsStaticZeroPaidCeiling MUST NOT certify victory with EnemyHp=10 while MinEnemyHp=0.");
                Check(HotEconomicUpperBounds.CannotBeat(in zeroCeil, in winEnemyHp0, in enemyHpPol, allowScoreTie: true)
                    && HotEconomicUpperBounds.MeetsStaticZeroPaidCeiling(in winEnemyHp0, in enemyHpPol),
                    "Suite 7 (R2-1): CannotBeat / MeetsStaticZeroPaidCeiling certifies Turn-1 0-loss win once EnemyHp==0.");

                HotIncumbentBound incHp10 = HotIncumbentBound.None;
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incHp10, in winEnemyHp10, in enemyHpPol);
                Check(incHp10.BestOverallEnemyHp == 10
                    && !HotEconomicUpperBounds.CannotBeatBound(in zeroCeil, in incHp10, in enemyHpPol, allowScoreTie: true),
                    "Suite 7 (R2-1): CannotBeatBound MUST respect BestOverallEnemyHp=10 > MinEnemyHp=0.");

                // End-to-end: primary ThievingHopper executes ESCAPE_MOVE on Turn 1; surviving minion has 10 HP;
                // depth-0 EndTurn wins with EnemyHp=10 (higher actionCount score), depth-1 PING6(minion)+EndTurn wins with EnemyHp=4!
                HotCardEffectOp[] fleeOps = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef ping6 = MakeTestCard(1, "PING6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotPowerDef minionPow = MakeSyntheticPowerDef(1, HotPowerId.MinionPower, HotPowerDomain.Core, "MINION_POWER", PowerType.Buff, HotHookMask.None);
                HotMonsterNode escapeNode = new()
                {
                    NodeId = 0, MoveId = "ESCAPE_MOVE", NodeKind = HotMonsterNodeKind.Move,
                    BaseDamage = 0, Repeats = 0, Attacks = [], NextNode = 0,
                    BranchTargets = [], BranchWeights = [], BranchRepeatTypes = [],
                    BranchMaxTimes = [], BranchCooldowns = [], Cooldown = 0,
                    MustPerformOnceBeforeRepeat = false, CannotRepeat = false,
                    ConditionalKind = HotMonsterConditionalKind.None, MoveEffects = [],
                };
                HotMonsterNode idleNode = new()
                {
                    NodeId = 0, MoveId = "IDLE_MOVE", NodeKind = HotMonsterNodeKind.Move,
                    BaseDamage = 0, Repeats = 0, Attacks = [], NextNode = 0,
                    BranchTargets = [], BranchWeights = [], BranchRepeatTypes = [],
                    BranchMaxTimes = [], BranchCooldowns = [], Cooldown = 0,
                    MustPerformOnceBeforeRepeat = false, CannotRepeat = false,
                    ConditionalKind = HotMonsterConditionalKind.None, MoveEffects = [],
                };
                HotMonsterMachine hopperMachine = new()
                {
                    MonsterDefId = 1, MonsterEntry = "THIEVING_HOPPER", InitialNode = 0, Nodes = [escapeNode],
                    NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["ESCAPE_MOVE"] = 0 },
                };
                HotMonsterMachine minionMachine = new()
                {
                    MonsterDefId = 2, MonsterEntry = "SYNTH_MINION", InitialNode = 0, Nodes = [idleNode],
                    NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["IDLE_MOVE"] = 0 },
                };
                HotMonsterDef hopperDef = new()
                {
                    DefId = 1, MonsterId = HotMonsterId.ThievingHopper, Entry = "THIEVING_HOPPER", TypeName = "ThievingHopper",
                    StateKind = HotMonsterStateKind.None, MachineIndex = 0,
                };
                HotMonsterDef minionDef = new()
                {
                    DefId = 2, Entry = "SYNTH_MINION", TypeName = "SynthMinion",
                    StateKind = HotMonsterStateKind.None, MachineIndex = 1,
                };
                HotRules fleeRules = BuildRichSyntheticRules(
                    [null!, ping6], fleeOps, [null!, minionPow], [null!],
                    enemyDamage: 0, baseMaxEnergy: 1, baseHandDraw: 1,
                    customMonsters: [null!, hopperDef, minionDef],
                    customMachines: [hopperMachine, minionMachine]);
                CombatHotState fleeState = MakeBaseState(90, 90, enemyHp: 50, energy: 1);
                fleeState.EnemyCount = 2;
                fleeState.RosterCount = 2;
                fleeState.ActiveEnemyRoster[1] = 1;
                fleeState.Enemies[1] = new HotEnemy
                {
                    Vital = new HotCreature
                    {
                        CombatId = 11, CurrentHp = 10, MaxHp = 10,
                        Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                        SlotIdx = 4,
                    },
                    MonsterDefId = 2,
                    CurrentMoveNode = 0,
                    Flags = HotEnemyFlags.Awake,
                };
                fleeState.PowerCount = 1;
                fleeState.Powers[0] = new HotPower { OwnerSlot = 4, PowerDefId = 1, Amount = 1 };
                HotPiles.AddCard(ref fleeState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

                fleeingMinionBundle = new HotRootBundle(fleeRules, fleeState, null);
                fleeingMinionPol = enemyHpPol;
                HotPassOutcome fleePruned = RunPassCustom(
                    fleeingMinionBundle, in fleeingMinionPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1);
                Check(fleePruned.HasVictory && fleePruned.BestKey.CombatEndedTurn == 1 && fleePruned.BestKey.EnemyHp == 4,
                    $"Suite 7 (R2-1): fleeing primary + 10-HP minion MUST NOT stop at depth-0 EnemyHp=10; expected EnemyHp=4, got won={fleePruned.HasVictory}, turn={fleePruned.BestKey.CombatEndedTurn}, enemyHp={fleePruned.BestKey.EnemyHp}.");
            }

            // ---- R2-2 (P1): Coordinator Phase-B MUST still run free-potion track when IsPaidTrackRetired() is true ----
            {
                HotCardEffectOp[] rockOps = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef hit6 = MakeTestCard(1, "HIT6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotPotionDef rockDef = MakeTestPotion(1, HotCustomPotionId.PotionShapedRock, "POTION_SHAPED_ROCK", PotionRarity.Token, TargetType.AnyEnemy, primaryValue: 12);
                HotPotionDef fireDef = MakeTestPotion(2, HotCustomPotionId.FirePotion, "FIRE_POTION", PotionRarity.Common, TargetType.AnyEnemy, primaryValue: 20);
                HotRules rockCoordRules = BuildRichSyntheticRules([null!, hit6], rockOps, [null!], [null!, rockDef, fireDef], enemyDamage: 4, baseMaxEnergy: 1, baseHandDraw: 1);

                // Case A: ONLY POTION_SHAPED_ROCK (staticPaidCeiling == Dead -> IsPaidTrackRetired() == true after 4-dmg 0-potion baseline)
                CombatHotState rockOnlyState = MakeBaseState(80, 90, enemyHp: 12, energy: 1, potionSlots: 1);
                rockOnlyState.Potions[0] = 1;
                HotPiles.AddCard(ref rockOnlyState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref rockOnlyState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref rockOnlyState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

                rockCoordBundle = new HotRootBundle(rockCoordRules, rockOnlyState, null);
                CombatRootSnapshot rockRoot = CombatRootSnapshot.CreateSyntheticForTest(rockCoordBundle);
                SolverDisplayNames emptyNames = SolverDisplayNames.CreateEmptyForTest();
                BattleDamageSnapshot zeroDmg = new(0, 0, 0, []);
                SearchPolicySnapshot smartPol = MakeCoordinatorTestPolicy(SolverPotionPolicy.Smart, dop: 1);
                rockCoordPol = new HotSearchPolicy(
                    rockRoot, zeroDmg, smartPol, rockCoordRules, in rockOnlyState,
                    HotPotionPolicy.BuildRootSlotCosts(rockRoot, in rockOnlyState, rockCoordRules));

                SolverResult rockCoordRes = HotSearchCoordinator.Solve(rockRoot, emptyNames, zeroDmg, smartPol, CancellationToken.None);
                Check(rockCoordRes.Snapshot.AllEnemiesDead
                    && rockCoordRes.ProjectedBattleHpLost == 0
                    && rockCoordRes.PotionCount == 1
                    && rockCoordRes.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (R2-2a): Coordinator with ONLY POTION_SHAPED_ROCK MUST run free Phase-B and certify 0-dmg win (not PracticalCompletion at 4 dmg), got hpLost={rockCoordRes.ProjectedBattleHpLost}, pot={rockCoordRes.PotionCount}, stop={rockCoordRes.StopReason}.");

                // Case B: [FIRE_POTION (cost 9, retired vs -400), POTION_SHAPED_ROCK (cost 0, NOT retired)] -> MUST still run free-only Phase-B!
                CombatHotState mixedState = MakeBaseState(80, 90, enemyHp: 12, energy: 1, potionSlots: 2);
                mixedState.Potions[0] = 2; // FirePotion (cost 9)
                mixedState.Potions[1] = 1; // PotionShapedRock (cost 0)
                HotPiles.AddCard(ref mixedState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref mixedState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref mixedState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

                CombatRootSnapshot mixedRoot = CombatRootSnapshot.CreateSyntheticForTest(new HotRootBundle(rockCoordRules, mixedState, null));
                SolverResult mixedRes = HotSearchCoordinator.Solve(mixedRoot, emptyNames, zeroDmg, smartPol, CancellationToken.None);
                Check(mixedRes.Snapshot.AllEnemiesDead
                    && mixedRes.ProjectedBattleHpLost == 0
                    && mixedRes.PotionHpRequired == 0
                    && mixedRes.PotionCount == 1
                    && mixedRes.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (R2-2b): Coordinator with retired FirePotion + unretired POTION_SHAPED_ROCK MUST run free Phase-B and win 0-dmg/0-paid, got hpLost={mixedRes.ProjectedBattleHpLost}, paidCost={mixedRes.PotionHpRequired}, pot={mixedRes.PotionCount}, stop={mixedRes.StopReason}.");
            }

            // ---- R2-3 (P1): Half-empty belt [Fortifier, empty] + double-triggered Alchemize (BurstPower) ----
            {
                HotPotionDef fortDef = MakeTestPotion(1, HotCustomPotionId.Fortifier, "FORTIFIER", PotionRarity.Uncommon, TargetType.Self);
                HotPotionDef fairyDef = MakeTestPotion(2, HotCustomPotionId.FairyInABottle, "FAIRY_IN_A_BOTTLE", PotionRarity.Rare, TargetType.Self);
                CombatHotState halfEmptyState = MakeBaseState(90, 90, enemyHp: 10, energy: 2, potionSlots: 2);
                halfEmptyState.Potions[0] = 1; // [Fortifier, empty], 0 Block!

                HotSearchPolicy alchHalfPol = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    hasAlchemizeInDeck: true, hasSozu: false,
                    emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0],
                    potionCarryHp: [0, 9, 18]);
                HotSearchPolicy alchSozuPol = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    hasAlchemizeInDeck: true, hasSozu: true,
                    emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0],
                    potionCarryHp: [0, 9, 18]);
                Check(!HotPotionPolicy.IsProvableNoOpPotionUse(in halfEmptyState, fortDef, isForced: false, in alchHalfPol, rules: null, currentExplicitPotionCount: 0),
                    "Suite 7 (R2-3): [Fortifier, empty] at 0 Block with !HasSozu && HasAlchemizeInDeck MUST NOT be filtered.");
                Check(HotPotionPolicy.IsProvableNoOpPotionUse(in halfEmptyState, fortDef, isForced: false, in alchSozuPol, rules: null, currentExplicitPotionCount: 0),
                    "Suite 7 (R2-3): [Fortifier, empty] at 0 Block with HasSozu=true remains filtered.");

                // End-to-end: BurstPower(1) doubles Alchemize (1 play -> 2 procured 18-HP potions!).
                // Without drinking Fortifier(9): only 1 empty slot -> 1 potion (+1800).
                // Drinking Fortifier(9) first: 2 empty slots -> 2 potions (+3600 - 900 = +2700, net +900!).
                HotCardEffectOp[] alchOps = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef alchCard = MakeTestCard(1, "ALCHEMIZE", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.Alchemize, canGenerateUnknown: true);
                HotCardDef kill10 = MakeTestCard(2, "KILL10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1);
                HotPowerDef burstPow = MakeSyntheticPowerDef(1, HotPowerId.BurstPower, HotPowerDomain.Core, "BURST_POWER", PowerType.Buff, HotHookMask.ModifyCardPlayCount | HotHookMask.AfterTurnEnd);
                HotRules alchRules = BuildRichSyntheticRules(
                    [null!, alchCard, kill10], alchOps, [null!, burstPow], [null!, fortDef, fairyDef],
                    enemyDamage: 0, baseMaxEnergy: 2, baseHandDraw: 2,
                    unlockedPotionPool: [2],
                    hasAnyHealOrUnknown: true,
                    hasAlchemizeSource: true,
                    hasGrowthSource: true);
                halfEmptyState.PowerCount = 1;
                halfEmptyState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 1 };
                halfEmptyState.ActiveHookMask = (ulong)(HotHookMask.ModifyCardPlayCount | HotHookMask.AfterTurnEnd);
                halfEmptyState.Rng[(int)HotRngStream.CombatPotionGeneration] = new HotRngState { S0 = 12345UL, S1 = 67890UL, S2 = 13579UL, S3 = 24680UL };
                HotPiles.AddCard(ref halfEmptyState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref halfEmptyState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);

                burstAlchBundle = new HotRootBundle(alchRules, halfEmptyState, null);
                burstAlchPol = alchHalfPol;
                HotPassOutcome alchPruned = RunPassCustom(
                    burstAlchBundle, in burstAlchPol, [9, -1],
                    allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1);
                long alchV = (long)alchPruned.BestKey.NetPersistentHpDeltaCenti - alchPruned.BestKey.NetPotionOpportunityCostCenti;
                Check(alchPruned.HasVictory && alchV == 2700 && alchPruned.BestKey.NetPersistentHpDeltaCenti == 3600 && alchPruned.BestKey.OptionalPaidPotionCount == 1,
                    $"Suite 7 (R2-3): [Fortifier, empty] + Burst Alchemize MUST drink Fortifier first to fit 2 generated potions (V=+2700, H=+3600), got won={alchPruned.HasVictory}, V={alchV}, H={alchPruned.BestKey.NetPersistentHpDeltaCenti}, paid={alchPruned.BestKey.OptionalPaidPotionCount}.");
            }

            // ---- R2-4 (P1): Post-victory horizon MUST include HasPotentialGrowthUpside (Turn-1 lethal + Turn-3 zero-weight GeneticAlgorithm) ----
            {
                HotCardEffectOp[] gaOps = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef retainKill = MakeTestCard(1, "RETAIN_KILL", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1, baseKeywords: HotCardKeywordMask.Retain);
                HotCardDef dummyCard = MakeTestCard(2, "WAIT_SKILL", CardType.Skill, TargetType.Self, cost: 1);
                HotCardDef gaCard = MakeTestCard(3, "GENETIC_ALGORITHM", CardType.Skill, TargetType.Self, cost: 1, block: 1, magic: 2, cardId: HotCustomCardId.GeneticAlgorithm, baseKeywords: HotCardKeywordMask.Exhaust);
                HotRules gaRules = BuildRichSyntheticRules(
                    [null!, retainKill, dummyCard, gaCard], gaOps, [null!], [null!],
                    enemyDamage: 0, baseMaxEnergy: 2, baseHandDraw: 1,
                    hasGrowthSource: true);
                CombatHotState gaState = MakeBaseState(90, 90, enemyHp: 10, energy: 2);
                gaState.Counters[(int)HotCounterSlot.BaseHandDraw] = 1;
                HotPiles.AddCard(ref gaState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Retain }, HotPileKind.Hand, 0);
                // Draw pile top=0 (drawn Turn 2): WAIT_SKILL; index 1 (drawn Turn 3): deck-version Exhaust GENETIC_ALGORITHM
                HotPiles.AddCard(ref gaState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref gaState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, Flags = HotCardFlags.HasDeckVersion, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Draw, 1);

                gaHorizonBundle = new HotRootBundle(gaRules, gaState, null);
                gaHorizonPol = new HotSearchPolicy(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    ignoreLongTermRewards: false, hasPotentialGrowthUpside: true, canStopAtHpTarget: true);
                HotPassOutcome gaPass = RunPassCustom(
                    gaHorizonBundle, in gaHorizonPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1);
                Check(gaPass.HasVictory && gaPass.BestKey.GrowthRewardCount == 1 && gaPass.BestKey.CombatEndedTurn == 3,
                    $"Suite 7 (R2-4a): Turn-1 lethal + Turn-3 zero-weight GeneticAlgorithm MUST NOT truncate at Turn 2; expected Turn-3 win with GrowthRewardCount=1, got won={gaPass.HasVictory}, turn={gaPass.BestKey.CombatEndedTurn}, growth={gaPass.BestKey.GrowthRewardCount}, stop={gaPass.StopReason}.");

                // Also verify full Coordinator Solve (checks SmallTreeWin & post-victory horizon together)
                CombatRootSnapshot gaRoot = CombatRootSnapshot.CreateSyntheticForTest(gaHorizonBundle);
                SolverResult gaCoordRes = HotSearchCoordinator.Solve(
                    gaRoot, SolverDisplayNames.CreateEmptyForTest(), new BattleDamageSnapshot(0, 0, 0, []),
                    MakeCoordinatorTestPolicy(SolverPotionPolicy.Disabled, ignoreLongTermRewards: false, dop: 1),
                    CancellationToken.None);
                Check(gaCoordRes.Snapshot.AllEnemiesDead && gaCoordRes.Snapshot.GrowthRewards.GeneticAlgorithm == 1 && gaCoordRes.CombatEndedTurn == 3,
                    $"Suite 7 (R2-4b): Coordinator Solve MUST reach Turn-3 zero-weight GeneticAlgorithm (not stop early), got won={gaCoordRes.Snapshot.AllEnemiesDead}, ga={gaCoordRes.Snapshot.GrowthRewards.GeneticAlgorithm}, turn={gaCoordRes.CombatEndedTurn}, stop={gaCoordRes.StopReason}.");
            }

            // ---- R2-5 (P2): 30M HP losing 22M HP MUST NOT wrap int positive; bound >= terminal across all extreme int HPs ----
            {
                int loss22mCenti = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                    endPlayerHp: 8_000_000, postCombatMonotoneHeal: 0,
                    initialPlayerHp: 30_000_000, endPlayerMaxHp: 30_000_000, initialPlayerMaxHp: 30_000_000,
                    deathSaveHpRestored: 0, growthHpCredit: 0,
                    bossHpRelief: BossHpRelief.None, ignoreLongTermRewards: true);
                Check(loss22mCenti == int.MinValue + 1 && loss22mCenti < 0,
                    $"Suite 7 (R2-5): 30M HP losing 22M HP MUST saturate to int.MinValue+1 ({int.MinValue + 1}), never wrap positive; got {loss22mCenti}.");

                HotSearchPolicy pol30m = new(30_000_000, 30_000_000, effectivePotionPolicy: SolverPotionPolicy.Disabled);
                HotTrackUpperBound rootZero30m = HotEconomicUpperBounds.ComputeStaticZeroPaidCeiling(in pol30m);
                Check(rootZero30m.IsBounded && rootZero30m.MaxValueCenti == 0L && rootZero30m.MaxNetHpDeltaCenti == 0
                    && rootZero30m.MaxValueCenti >= loss22mCenti && rootZero30m.MaxNetHpDeltaCenti >= loss22mCenti,
                    $"Suite 7 (R2-5): root bound (0,0) MUST dominate 22M-HP-loss terminal ({loss22mCenti}).");

                // Node at 8M/30M (exact -2.2B < int.MinValue+1) MUST return Unbounded so it never under-bounds saturated terminal!
                Check(!HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        8_000_000, 30_000_000, 0, 0, 0, 0, 0, allowPaidOptionalPotions: false, in pol30m, out _, out _),
                    "Suite 7 (R2-5): node at 8M/30M (exact -2.2B centi-HP) MUST return Unbounded.");

                // Extreme int.MaxValue HP loss & huge potion spend never wrap sign and preserve bound >= terminal!
                int extremeLoss = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                    1, 0, int.MaxValue, int.MaxValue, int.MaxValue, 0, 0, BossHpRelief.None, true);
                int extremeGain = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                    int.MaxValue, 0, 1, int.MaxValue, int.MaxValue, 0, 0, BossHpRelief.None, true);
                HotSearchPolicy extremePol = new(int.MaxValue, int.MaxValue, effectivePotionPolicy: SolverPotionPolicy.Smart);
                int extremePotCost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(50_000_000, 1, in extremePol);
                int roundMax = HotRouteQuality.RoundCentiToHp(int.MaxValue);
                int roundMin = HotRouteQuality.RoundCentiToHp(int.MinValue + 1);
                Check(extremeLoss == int.MinValue + 1 && extremeGain == int.MaxValue
                    && extremePotCost == int.MaxValue && extremePotCost > 0
                    && roundMax > 0 && roundMin < 0,
                    $"Suite 7 (R2-5): extreme int boundaries must saturate safely without wrap (loss={extremeLoss}, gain={extremeGain}, pot={extremePotCost}, rMax={roundMax}, rMin={roundMin}).");

                // Paid track with extreme negative base (-2.15B) + huge BloodPotion spend: must return Unbounded (never B_V < L - C)!
                HotSearchPolicy extremePaidPol = new(
                    initialPlayerHp: 30_000_000, initialPlayerMaxHp: 30_000_000,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0011,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [650_000_000, 900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindBloodPotion, HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [20, 0]);
                bool boundedExtremeNode = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    8_500_000, 30_000_000, 0, 0, 0, 0, 0, 0, in extremePaidPol, out long extV, out int extH);
                int termSatH = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(
                    8_500_000, 0, 30_000_000, 30_000_000, 30_000_000, 0, 0, BossHpRelief.None, true);
                long termSatV = (long)termSatH - 900L;
                Check(!boundedExtremeNode || (extV >= termSatV && extH >= termSatH),
                    $"Suite 7 (R2-5): extreme paid node bound MUST be Unbounded or >= saturated terminal ({termSatV},{termSatH}), got bounded={boundedExtremeNode} ({extV},{extH}).");
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7Opt2(
                out HotRootBundle opt2NarrowBeamBundle,
                out HotSearchPolicy opt2NarrowBeamPol,
                out HotRootBundle opt2BranchTruncBundle,
                out HotSearchPolicy opt2BranchTruncPol)
            {
            // ---- Wave A Opt #2 (1/5): Narrow Beam truncation with dominated dropped nodes STILL certifies CertifiedCompletion ----
            // Also verifies No-Victory safety guard: dropped unproven-win node MUST block IsNoVictoryExhausted!
            {
                HotCardEffectOp[] ops =
                [
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.UseCardMagic),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef cleanBlk8 = MakeTestCard(1, "CLEAN_BLK8", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, block: 8, opStart: 0, opCount: 2);
                HotCardDef hurt6 = MakeTestCard(2, "HURT_PING6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 12, magic: 6, opStart: 2, opCount: 2);
                HotCardDef hurt7 = MakeTestCard(3, "HURT_PING7", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 11, magic: 7, opStart: 2, opCount: 2);
                HotCardDef hurt8 = MakeTestCard(4, "HURT_PING8", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, magic: 8, opStart: 2, opCount: 2);
                HotCardDef hurt9 = MakeTestCard(5, "HURT_PING9", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 9, magic: 9, opStart: 2, opCount: 2);
                HotCardDef hurt10 = MakeTestCard(6, "HURT_PING10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 8, magic: 10, opStart: 2, opCount: 2);
                HotCardDef finish15 = MakeTestCard(7, "FINISH_15", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 15, opStart: 4, opCount: 1);
                HotCardDef stallBlk = MakeTestCard(8, "STALL_BLK", CardType.Skill, TargetType.Self, cost: 1, block: 10, opStart: 5, opCount: 1);
                HotRules rOpt2a = BuildRichSyntheticRules(
                    [null!, cleanBlk8, hurt6, hurt7, hurt8, hurt9, hurt10, finish15, stallBlk],
                    ops, [null!], [null!], enemyDamage: 10, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState sOpt2a = MakeBaseState(90, 90, enemyHp: 25, energy: 1);
                sOpt2a.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                for (ushort i = 1; i <= 6; i++)
                    HotPiles.AddCard(ref sOpt2a, new HotCard { CardDefId = i, CardUid = i, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, i - 1);
                HotPiles.AddCard(ref sOpt2a, new HotCard { CardDefId = 7, CardUid = 7, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref sOpt2a, new HotCard { CardDefId = 8, CardUid = 8, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

                opt2NarrowBeamBundle = new HotRootBundle(rOpt2a, sOpt2a, null);
                opt2NarrowBeamPol = new HotSearchPolicy(90, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled, ignoreLongTermRewards: true);

                HotPassOutcome narrowCert = RunPassCustom(
                    opt2NarrowBeamBundle, in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 2);
                Check(narrowCert.HasVictory
                    && narrowCert.BestKey.ProjectedBattleHpLost == 2
                    && narrowCert.BestKey.CombatEndedTurn == 2
                    && narrowCert.Stats.HitBeamLimit
                    && !narrowCert.WasLosslesslyExhausted
                    && narrowCert.DroppedZeroPaidUpperBound.IsBounded
                    && narrowCert.DroppedZeroPaidUpperBound.MaxValueCenti <= -600L
                    && narrowCert.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-1a): narrow beamWidth=2 truncation with strictly dominated dropped nodes MUST still certify CertifiedCompletion (got won={narrowCert.HasVictory}, hpLost={narrowCert.BestKey.ProjectedBattleHpLost}, turn={narrowCert.BestKey.CombatEndedTurn}, hitBeam={narrowCert.Stats.HitBeamLimit}, exh={narrowCert.WasLosslesslyExhausted}, dropV={narrowCert.DroppedZeroPaidUpperBound.MaxValueCenti}, stop={narrowCert.StopReason}).");

                // No-Victory safety guard: when kept branches all die while dropped nodes remain unproven,
                // DroppedAnyUnprovenWin MUST block IsNoVictoryExhausted!
                HotRules rNoWinGuard = BuildRichSyntheticRules(
                    [null!, cleanBlk8, hurt6, hurt7, hurt8, hurt9, hurt10, stallBlk],
                    ops, [null!], [null!], enemyDamage: 100, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState sNoWin = MakeBaseState(90, 90, enemyHp: 500, energy: 1);
                sNoWin.Counters[(int)HotCounterSlot.BaseHandDraw] = 1;
                for (ushort i = 1; i <= 6; i++)
                    HotPiles.AddCard(ref sNoWin, new HotCard { CardDefId = i, CardUid = i, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, i - 1);
                HotPiles.AddCard(ref sNoWin, new HotCard { CardDefId = 7, CardUid = 7, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPassOutcome noWinDropped = RunPassCustom(
                    new HotRootBundle(rNoWinGuard, sNoWin, null), in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 2);
                Check(!noWinDropped.HasVictory
                    && noWinDropped.Stats.HitBeamLimit
                    && noWinDropped.DroppedAnyUnprovenWin
                    && !noWinDropped.IsNoVictoryExhausted
                    && noWinDropped.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-1b): dropped unproven-win node MUST block No-Victory certification (got won={noWinDropped.HasVictory}, hitBeam={noWinDropped.Stats.HitBeamLimit}, dropUnproven={noWinDropped.DroppedAnyUnprovenWin}, noWinExh={noWinDropped.IsNoVictoryExhausted}, stop={noWinDropped.StopReason}).");

                // ---- Wave A Opt #2 (2/5): Counterexample guard — dropped node upper bound >= incumbent MUST NOT certify ----
                HotCardDef reckless20 = MakeTestCard(1, "RECKLESS_20", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 20, block: 10, magic: 4, opStart: 0, opCount: 3);
                HotCardDef reckless19 = MakeTestCard(2, "RECKLESS_19", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 19, block: 10, magic: 4, opStart: 0, opCount: 3);
                HotCardDef reckless18 = MakeTestCard(3, "RECKLESS_18", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 18, block: 10, magic: 4, opStart: 0, opCount: 3);
                HotCardDef safeBlkA = MakeTestCard(4, "SAFE_BLK_A", CardType.Skill, TargetType.Self, cost: 1, block: 10, opStart: 5, opCount: 1);
                HotCardDef safeBlkB = MakeTestCard(5, "SAFE_BLK_B", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 1, block: 10, opStart: 0, opCount: 2);
                HotCardDef safeBlkC = MakeTestCard(6, "SAFE_BLK_C", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 2, block: 10, opStart: 0, opCount: 2);
                HotRules rOpt2b = BuildRichSyntheticRules(
                    [null!, reckless20, reckless19, reckless18, safeBlkA, safeBlkB, safeBlkC, finish15, stallBlk],
                    ops, [null!], [null!], enemyDamage: 10, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState sOpt2b = MakeBaseState(90, 90, enemyHp: 30, energy: 1);
                sOpt2b.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                for (ushort i = 1; i <= 6; i++)
                    HotPiles.AddCard(ref sOpt2b, new HotCard { CardDefId = i, CardUid = i, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, i - 1);
                HotPiles.AddCard(ref sOpt2b, new HotCard { CardDefId = 7, CardUid = 7, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref sOpt2b, new HotCard { CardDefId = 8, CardUid = 8, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotPassOutcome counterGuard = RunPassCustom(
                    new HotRootBundle(rOpt2b, sOpt2b, null), in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 2);
                Check(counterGuard.HasVictory
                    && counterGuard.BestKey.ProjectedBattleHpLost == 4
                    && counterGuard.Stats.HitBeamLimit
                    && counterGuard.DroppedZeroPaidUpperBound.IsBounded
                    && counterGuard.DroppedZeroPaidUpperBound.MaxValueCenti == 0L
                    && counterGuard.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-2): dropped full-HP node (V=0) MUST prevent false CertifiedCompletion on 4-dmg win (got won={counterGuard.HasVictory}, hpLost={counterGuard.BestKey.ProjectedBattleHpLost}, hitBeam={counterGuard.Stats.HitBeamLimit}, dropV={counterGuard.DroppedZeroPaidUpperBound.MaxValueCenti}, stop={counterGuard.StopReason}).");

                // ---- Wave A Opt #2 (3/5): Unmaterialized branch truncation falls back to parent admissible upper bound ----
                HotCardEffectOp[] brOps =
                [
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.LiteralAmount, arg0: 10),
                    new HotCardEffectOp(HotCardOpKind.GainEnergy, HotCardOpFlags.LiteralAmount, arg0: 1),
                    new HotCardEffectOp(HotCardOpKind.Draw, HotCardOpFlags.LiteralAmount, arg0: 4),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef brClean = MakeTestCard(1, "BR_CLEAN", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, block: 8, opStart: 0, opCount: 2);
                HotCardDef brHurtSurge = MakeTestCard(2, "BR_HURT_SURGE", CardType.Skill, TargetType.Self, cost: 1, opStart: 2, opCount: 3);
                HotCardDef brFinish = MakeTestCard(3, "BR_FINISH", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 15, opStart: 5, opCount: 1);
                HotCardDef brWait = MakeTestCard(4, "BR_WAIT", CardType.Skill, TargetType.Self, cost: 1, block: 5, opStart: 6, opCount: 1);
                HotCardDef brExtra1 = MakeTestCard(5, "BR_EXTRA1", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 3, opStart: 5, opCount: 1);
                HotCardDef brExtra2 = MakeTestCard(6, "BR_EXTRA2", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 4, opStart: 5, opCount: 1);
                HotRules rOpt2c = BuildRichSyntheticRules(
                    [null!, brClean, brHurtSurge, brFinish, brWait, brExtra1, brExtra2],
                    brOps, [null!], [null!], enemyDamage: 10, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState sOpt2c = MakeBaseState(90, 90, enemyHp: 25, energy: 1);
                sOpt2c.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 4, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 5, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 2);
                HotPiles.AddCard(ref sOpt2c, new HotCard { CardDefId = 6, CardUid = 6, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 3);
                opt2BranchTruncBundle = new HotRootBundle(rOpt2c, sOpt2c, null);
                opt2BranchTruncPol = opt2NarrowBeamPol;
                HotPassOutcome parentFallbackCert = RunPassCustom(
                    opt2BranchTruncBundle, in opt2BranchTruncPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 64, maxCardBranchesPerNode: 2);
                Check(parentFallbackCert.HasVictory
                    && parentFallbackCert.BestKey.ProjectedBattleHpLost == 2
                    && parentFallbackCert.Stats.BranchTruncations > 0
                    && !parentFallbackCert.Stats.HitBeamLimit
                    && parentFallbackCert.DroppedZeroPaidUpperBound.IsBounded
                    && parentFallbackCert.DroppedZeroPaidUpperBound.MaxValueCenti <= -1000L
                    && parentFallbackCert.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-3a): unmaterialized branch truncation on hurt parent (V<=-1000) MUST fall back to parent bound and certify CertifiedCompletion (got won={parentFallbackCert.HasVictory}, hpLost={parentFallbackCert.BestKey.ProjectedBattleHpLost}, brTrunc={parentFallbackCert.Stats.BranchTruncations}, hitBeam={parentFallbackCert.Stats.HitBeamLimit}, dropV={parentFallbackCert.DroppedZeroPaidUpperBound.MaxValueCenti}, stop={parentFallbackCert.StopReason}).");

                // Unmaterialized branch truncation directly on clean 90/90 root (V=0) MUST block false certification of 4-dmg win!
                HotPassOutcome rootBranchTruncGuard = RunPassCustom(
                    new HotRootBundle(rOpt2b, sOpt2b, null), in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 64, maxCardBranchesPerNode: 2);
                Check(rootBranchTruncGuard.HasVictory
                    && rootBranchTruncGuard.Stats.BranchTruncations > 0
                    && rootBranchTruncGuard.DroppedZeroPaidUpperBound.IsBounded
                    && rootBranchTruncGuard.DroppedZeroPaidUpperBound.MaxValueCenti == 0L
                    && rootBranchTruncGuard.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-3b): unmaterialized branch truncation on 90/90 root (V=0) MUST NOT certify 4-dmg win (got won={rootBranchTruncGuard.HasVictory}, brTrunc={rootBranchTruncGuard.Stats.BranchTruncations}, dropV={rootBranchTruncGuard.DroppedZeroPaidUpperBound.MaxValueCenti}, stop={rootBranchTruncGuard.StopReason}).");

                // ---- Wave A Opt #2 (4/5): DuplicateCardsPruned & Unbounded dropped node poison dropped bounds ----
                // 4a: DuplicateCardsPruned poisons dropped upper bound to Unbounded and prevents CertifiedCompletion!
                CombatHotState sDupPoison = MakeBaseState(90, 90, enemyHp: 25, energy: 1);
                sDupPoison.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 2, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2); // duplicate HURT_PING6!
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 4, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 3);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 5, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 4);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 6, CardUid = 6, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 5);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 7, CardUid = 7, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref sDupPoison, new HotCard { CardDefId = 8, CardUid = 8, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotPassOutcome dupPoisoned = RunPassCustom(
                    new HotRootBundle(rOpt2a, sDupPoison, null), in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    disableDuplicateHandPruning: false, beamWidth: 2);
                Check(dupPoisoned.Stats.DuplicateCardsPruned > 0
                    && !dupPoisoned.DroppedZeroPaidUpperBound.IsBounded
                    && dupPoisoned.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-4a): DuplicateCardsPruned={dupPoisoned.Stats.DuplicateCardsPruned} MUST poison dropped bound to Unbounded and block CertifiedCompletion (got bounded={dupPoisoned.DroppedZeroPaidUpperBound.IsBounded}, stop={dupPoisoned.StopReason}).");

                // 4b: Dropping an Unbounded node (active RegenPotion stacks on Paid track) poisons DroppedPaidBound!
                HotPowerDef regenPow4b = MakeSyntheticPowerDef(1, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotPotionDef regenPot4b = MakeTestPotion(1, HotCustomPotionId.RegenPotion, "REGEN_POTION", PotionRarity.Uncommon, TargetType.Self, primaryValue: 5, canHeal: true);
                HotRules rUnbDrop = BuildRichSyntheticRules(
                    [null!, cleanBlk8, hurt6, hurt7, hurt8, hurt9, hurt10, finish15, stallBlk],
                    ops, [null!, regenPow4b], [null!, regenPot4b], enemyDamage: 10, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState sUnbDrop = MakeBaseState(60, 90, enemyHp: 25, energy: 1, potionSlots: 1);
                sUnbDrop.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                sUnbDrop.Potions[0] = 1;
                for (ushort i = 1; i <= 6; i++)
                    HotPiles.AddCard(ref sUnbDrop, new HotCard { CardDefId = i, CardUid = i, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, i - 1);
                HotPiles.AddCard(ref sUnbDrop, new HotCard { CardDefId = 7, CardUid = 7, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref sUnbDrop, new HotCard { CardDefId = 8, CardUid = 8, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotSearchPolicy polUnbDrop = new(
                    60, 90, effectivePotionPolicy: SolverPotionPolicy.Smart, ignoreLongTermRewards: true,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindRegenPotion],
                    paidSlotHealParam: [5],
                    regenPowerDefId: 1,
                    potionCarryHp: [0, 9]);
                HotPassOutcome unbDropPass = RunPassCustom(
                    new HotRootBundle(rUnbDrop, sUnbDrop, null), in polUnbDrop, [9],
                    allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                    beamWidth: 2);
                Check(unbDropPass.Stats.HitBeamLimit
                    && !unbDropPass.DroppedPaidUpperBound.IsBounded
                    && unbDropPass.StopReason != SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt2-4b): dropping active-Regen Unbounded Paid node MUST poison DroppedPaidUpperBound and block CertifiedCompletion (got hitBeam={unbDropPass.Stats.HitBeamLimit}, paidDropBounded={unbDropPass.DroppedPaidUpperBound.IsBounded}, stop={unbDropPass.StopReason}).");

                // ---- Wave A Opt #2 (5/5): DOP=1 == DOP=8 bit-exact parity + 0 B worker hot-path allocation ----
                // Warm up the same expander instance once, then verify exact DOP=1 == DOP=8 parity and 0 B worker allocation!
                HotPassOutcome detBeam1 = RunPassCustom(opt2NarrowBeamBundle, in opt2NarrowBeamPol, [], false, false, false, 0, dop: 1, beamWidth: 2, warmupSameExpander: true);
                HotPassOutcome detBeam8 = RunPassCustom(opt2NarrowBeamBundle, in opt2NarrowBeamPol, [], false, false, false, 0, dop: 8, beamWidth: 2, warmupSameExpander: true);
                HotTrackUpperBound detBeam1Prov = detBeam1.ProvableZeroPaidUpperBound;
                HotTrackUpperBound detBeam8Prov = detBeam8.ProvableZeroPaidUpperBound;
                HotTrackUpperBound detBeam1Drop = detBeam1.DroppedZeroPaidUpperBound;
                HotTrackUpperBound detBeam8Drop = detBeam8.DroppedZeroPaidUpperBound;
                Check(detBeam1.BestKey == detBeam8.BestKey
                    && detBeam1.StopReason == SearchStopReason.CertifiedCompletion
                    && detBeam8.StopReason == SearchStopReason.CertifiedCompletion
                    && HotTrackUpperBound.CompareLex(in detBeam1Prov, in detBeam8Prov) == 0
                    && HotTrackUpperBound.CompareLex(in detBeam1Drop, in detBeam8Drop) == 0
                    && detBeam1.Stats.ExpandedParents == detBeam8.Stats.ExpandedParents
                    && detBeam1.Stats.Transitions == detBeam8.Stats.Transitions
                    && detBeam1.Stats.WorkerAllocatedBytes == 0
                    && detBeam8.Stats.WorkerAllocatedBytes == 0,
                    $"Suite 7 (Opt2-5a): Narrow-beam certification MUST have DOP=1 == DOP=8 bit-exact parity and 0 B worker alloc (nodes={detBeam1.Stats.ExpandedParents}/{detBeam8.Stats.ExpandedParents}, alloc={detBeam1.Stats.WorkerAllocatedBytes}/{detBeam8.Stats.WorkerAllocatedBytes}, stop={detBeam1.StopReason}/{detBeam8.StopReason}).");

                HotPassOutcome detBr1 = RunPassCustom(opt2BranchTruncBundle, in opt2BranchTruncPol, [], false, false, false, 0, dop: 1, beamWidth: 64, maxCardBranchesPerNode: 2, warmupSameExpander: true);
                HotPassOutcome detBr8 = RunPassCustom(opt2BranchTruncBundle, in opt2BranchTruncPol, [], false, false, false, 0, dop: 8, beamWidth: 64, maxCardBranchesPerNode: 2, warmupSameExpander: true);
                HotTrackUpperBound detBr1Prov = detBr1.ProvableZeroPaidUpperBound;
                HotTrackUpperBound detBr8Prov = detBr8.ProvableZeroPaidUpperBound;
                HotTrackUpperBound detBr1Drop = detBr1.DroppedZeroPaidUpperBound;
                HotTrackUpperBound detBr8Drop = detBr8.DroppedZeroPaidUpperBound;
                Check(detBr1.BestKey == detBr8.BestKey
                    && detBr1.StopReason == SearchStopReason.CertifiedCompletion
                    && detBr8.StopReason == SearchStopReason.CertifiedCompletion
                    && HotTrackUpperBound.CompareLex(in detBr1Prov, in detBr8Prov) == 0
                    && HotTrackUpperBound.CompareLex(in detBr1Drop, in detBr8Drop) == 0
                    && detBr1.Stats.ExpandedParents == detBr8.Stats.ExpandedParents
                    && detBr1.Stats.Transitions == detBr8.Stats.Transitions
                    && detBr1.Stats.WorkerAllocatedBytes == 0
                    && detBr8.Stats.WorkerAllocatedBytes == 0,
                    $"Suite 7 (Opt2-5b): Parent-fallback branch-truncation certification MUST have DOP=1 == DOP=8 bit-exact parity and 0 B worker alloc (nodes={detBr1.Stats.ExpandedParents}/{detBr8.Stats.ExpandedParents}, alloc={detBr1.Stats.WorkerAllocatedBytes}/{detBr8.Stats.WorkerAllocatedBytes}, stop={detBr1.StopReason}/{detBr8.StopReason}).");
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7Opt3()
            {
            // ---- Wave A Opt #3 (1): Full belt mixed [BloodPotion, FruitJuice, RegenPotion] + drop credit: strictly tighter & early Paid retirement ----
            {
                // 1a: Full belt at 90/90 + IgnoreLongTermRewards=true + 9-HP drop credit:
                // Old per-slot relaxation gave phantom +900 replacement credit without paying potion spend!
                // Exact subsets: {} -> (0,0); {FJ} -> (-200,+1400); {Blood} -> (-300,+900); {Regen} -> (-1300,+900).
                HotSearchPolicy mixedFull90 = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    ignoreLongTermRewards: true,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0111,
                    paidHealPotionSlotMask: 0b0111,
                    paidFruitJuiceSlotMask: 0b0010,
                    paidSlotMinSpendCenti: [1200, 1600, 2200],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                    ],
                    paidSlotHealParam: [20, 5, 5],
                    regenPowerDefId: 1);

                HotTrackUpperBound paidCeil90 = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in mixedFull90);
                bool okNode90 = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, emptyPotionSlots: 0, potionMask: 0, currentNetPotionCostCenti: 0,
                    allowPaidOptionalPotions: true, in mixedFull90, out long nodeV90, out int nodeH90, activeRegenStacks: 0);
                HotRouteKey zeroWin90 = MakeCleanWinKey(0, 0, optionalPaidCount: 0, projectedBattleHpLost: 0, endTurn: 1);
                Check(paidCeil90.IsBounded && paidCeil90.MaxValueCenti == -200 && paidCeil90.MaxNetHpDeltaCenti == 1400
                    && okNode90 && nodeV90 == 0 && nodeH90 == 0
                    && HotEconomicUpperBounds.CannotBeat(in paidCeil90, in zeroWin90, in mixedFull90, allowScoreTie: true)
                    && !HotPotionPolicy.CanAnyPaidPotionImproveOn(in zeroWin90, in mixedFull90),
                    $"Suite 7 (Opt3-1a): full-belt mixed [Blood,FJ,Regen]+drop9 at 90/90 MUST tighten node to (0,0) (vs old +900) and retire Paid (-200 < 0); got paid=({paidCeil90.IsBounded},{paidCeil90.MaxValueCenti},{paidCeil90.MaxNetHpDeltaCenti}), node=({okNode90},{nodeV90},{nodeH90}).");

                // 1b: Shared headroom + FruitJuice-Blood interaction at 70/90 (headroom=20) with [Blood(1200), FJ(1600), Regen(1400)] + drop 900:
                // Old per-slot relaxation summed Blood(+700) + Regen(+100) + drop(+900) = +1700.
                // Exact subsets: {Blood} -> (+1500, +2700), {Blood,FJ} -> (+1500, +4300, 2 pots), {Blood,Regen} -> (+300), {FJ,Regen} -> (+900).
                HotSearchPolicy mixedShared70 = new(
                    initialPlayerHp: 70, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    ignoreLongTermRewards: false,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0111,
                    paidHealPotionSlotMask: 0b0111,
                    paidFruitJuiceSlotMask: 0b0010,
                    paidSlotMinSpendCenti: [1200, 1600, 1400],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                    ],
                    paidSlotHealParam: [20, 5, 5],
                    regenPowerDefId: 1);
                HotTrackUpperBound paidCeil70 = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in mixedShared70);
                Check(paidCeil70.IsBounded
                    && paidCeil70.MaxValueCenti == 1500
                    && paidCeil70.MaxNetHpDeltaCenti == 4300
                    && paidCeil70.MinProjectedBattlePotions == 2,
                    $"Suite 7 (Opt3-1b): shared-headroom [Blood,FJ,Regen]+drop9 MUST tighten to (+1500,+4300,pot>=2) vs old +1700; got ({paidCeil70.IsBounded},{paidCeil70.MaxValueCenti},{paidCeil70.MaxNetHpDeltaCenti},pot>={paidCeil70.MinProjectedBattlePotions}).");

                // 1c: MeatOnTheBone(12, 50%) non-monotone dual-endpoint with BloodPotion(20%, cost=2000) at 40/90:
                // Old relaxation double-counted Meat(+1200) + Blood(+1800) - 2000 = +1000; exact subset evaluates max(58, 45+12)-40-20 = -200!
                PostCombatRelicHealProfile meat12 = new(UnconditionalHeal: 0, WoundedHeal: 12, WoundedHpPercent: 50);
                HotRelicTargetEntry meatTarget = new(RelicCounterId.MeatOnTheBone, 0xFF, 1, 1, 1, 1, 0);
                HotSearchPolicy meatBloodPol = new(
                    initialPlayerHp: 40, initialPlayerMaxHp: 90,
                    postCombatRelicHeal: meat12,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [2000],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindBloodPotion],
                    paidSlotHealParam: [20],
                    relicTargets: [meatTarget]);
                HotTrackUpperBound meatPaidCeil = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in meatBloodPol);
                HotRouteKey meatZeroWin = MakeCleanWinKey(1200, 0, optionalPaidCount: 0, projectedBattleHpLost: 0, endTurn: 1, allRelicSatisfied: true);
                Check(meatPaidCeil.IsBounded && meatPaidCeil.MaxValueCenti == -200 && meatPaidCeil.MaxNetHpDeltaCenti == 1800
                    && HotEconomicUpperBounds.CannotBeat(in meatPaidCeil, in meatZeroWin, in meatBloodPol, allowScoreTie: true),
                    $"Suite 7 (Opt3-1c): MeatOnTheBone + BloodPotion at 40/90 MUST tighten Paid ceiling to (-200,+1800) vs old +1000 and retire Paid against +1200 Meat win; got ({meatPaidCeil.IsBounded},{meatPaidCeil.MaxValueCenti},{meatPaidCeil.MaxNetHpDeltaCenti}).");

                // 1d: End-to-end Coordinator Solve on full belt [Blood,FJ,Regen] + drop9 + IgnoreLongTermRewards=true retires Paid track cleanly!
                HotCardEffectOp[] killOps = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef kill10 = MakeTestCard(1, "KILL10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1);
                HotPowerDef regenPow1d = MakeSyntheticPowerDef(1, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotPotionDef bloodPot1d = MakeTestPotion(1, HotCustomPotionId.BloodPotion, "BLOOD_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 20, canHeal: true);
                HotPotionDef fjPot1d = MakeTestPotion(2, HotCustomPotionId.FruitJuice, "FRUIT_JUICE", PotionRarity.Rare, TargetType.Self, primaryValue: 5, canHeal: true);
                HotPotionDef regenPot1d = MakeTestPotion(3, HotCustomPotionId.RegenPotion, "REGEN_POTION", PotionRarity.Uncommon, TargetType.Self, primaryValue: 5, canHeal: true);
                HotRules rules1d = BuildRichSyntheticRules(
                    [null!, kill10], killOps, [null!, regenPow1d], [null!, bloodPot1d, fjPot1d, regenPot1d],
                    enemyDamage: 0, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState state1d = MakeBaseState(90, 90, enemyHp: 10, energy: 1, potionSlots: 3);
                state1d.Potions[0] = 1;
                state1d.Potions[1] = 2;
                state1d.Potions[2] = 3;
                HotPiles.AddCard(ref state1d, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                CombatRootSnapshot root1d = CombatRootSnapshot.CreateSyntheticForTest(
                    new HotRootBundle(rules1d, state1d, null),
                    potionRewardOutlook: new PotionRewardOutlook(
                        DropChance: 1f,
                        BeltFull: true,
                        ProcureBlocked: false,
                        Forecast: PotionRewardForecast.Drop,
                        ForecastPotionId: "FIRE_POTION",
                        ForecastPotionStrategicHpCost: 9)
                    {
                        Enabled = true,
                    });
                SolverResult res1d = HotSearchCoordinator.Solve(
                    root1d, SolverDisplayNames.CreateEmptyForTest(), new BattleDamageSnapshot(0, 0, 0, []),
                    MakeCoordinatorTestPolicy(SolverPotionPolicy.Smart, ignoreLongTermRewards: true, dop: 1),
                    CancellationToken.None);
                Check(res1d.Snapshot.AllEnemiesDead && res1d.ProjectedBattleHpLost == 0 && res1d.PotionCount == 0
                    && res1d.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt3-1d): Coordinator full-belt [Blood,FJ,Regen]+drop9 MUST retire Paid track and certify 0-potion win; got won={res1d.Snapshot.AllEnemiesDead}, hpLost={res1d.ProjectedBattleHpLost}, pot={res1d.PotionCount}, stop={res1d.StopReason}.");
            }

            // ---- Wave A Opt #3 (2): Live RegenPower(3) + remaining RegenPotion(5) exact joint triangular sum (3+5)*9/2 = 36 ----
            {
                HotSearchPolicy jointRegenPol = new(
                    initialPlayerHp: 50, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0001,
                    paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [2200],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindRegenPotion],
                    paidSlotHealParam: [5],
                    regenPowerDefId: 1);

                // At 50/90 with activeRegenStacks=3 and remaining RegenPotion(5, cost=2200):
                // S={} -> T(3)=6 -> 56/90 -> (+600, +600);
                // S={Regen(5)} -> T(3+5)=36 -> 86/90 -> H=+3600, V=3600-2200=+1400 (NEVER naive T(3)+T(5)=21 -> -100!).
                bool okTerm = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    50, 90, 0, 0, 1, potionMask: 0, currentNetPotionCostCenti: 0,
                    allowPaidOptionalPotions: true, in jointRegenPol, out long vTerm, out int hTerm, activeRegenStacks: 3);
                bool okPaid = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    50, 90, 0, 0, 1, potionMask: 0, optionalPaidPotionCount: 0, currentNetPotionCostCenti: 0,
                    in jointRegenPol, out long vPaid, out int hPaid, activeRegenStacks: 3);
                Check(okTerm && vTerm == 1400 && hTerm == 3600
                    && okPaid && vPaid == 1400 && hPaid == 3600,
                    $"Suite 7 (Opt3-2a): live Regen(3) + RegenPotion(5) MUST use exact joint T(8)=36 -> (+1400,+3600), got term=({okTerm},{vTerm},{hTerm}), paid=({okPaid},{vPaid},{hPaid}).");

                // MaxHP capping: at 70/90 (headroom=20 < 36), S={} gives 76/90 (+600,+600), S={Regen(5)} caps at 90/90 (-200,+2000) -> Any=(+600,+600), Paid=(-200,+2000)!
                bool okCapTerm = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    70, 90, 0, 0, 1, potionMask: 0, currentNetPotionCostCenti: 0,
                    allowPaidOptionalPotions: true, in jointRegenPol, out long vCapTerm, out int hCapTerm, activeRegenStacks: 3);
                bool okCapPaid = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    70, 90, 0, 0, 1, potionMask: 0, optionalPaidPotionCount: 0, currentNetPotionCostCenti: 0,
                    in jointRegenPol, out long vCapPaid, out int hCapPaid, activeRegenStacks: 3);
                Check(okCapTerm && vCapTerm == 2600 && hCapTerm == 2600
                    && okCapPaid && vCapPaid == 1800 && hCapPaid == 4000,
                    $"Suite 7 (Opt3-2b): live Regen(3) + RegenPotion(5) at 70/90 (root 50/90) MUST cap at 90/90; expected Any=(+2600,+2600) Paid=(+1800,+4000), got Any=({okCapTerm},{vCapTerm},{hCapTerm}), Paid=({okCapPaid},{vCapPaid},{hCapPaid}).");
            }

            // ---- Wave A Opt #3 (3): FruitJuice under IgnoreLongTermRewards=true reversing MaxHP deficit below InitialPlayerMaxHp ----
            {
                // Two FruitJuice(+5, cost=900) at 60/85 (5 below InitialPlayerMaxHp=90) with IgnoreLongTermRewards=true:
                // S={} -> 60/85 -> (-500, -500)
                // S={FJ1} -> 65/90 -> H=+500 (deficit reversed!), V=-400
                // S={FJ1,FJ2} -> 70/95 -> H=+1000 (above 90 gets 0 MaxHP bonus), V=-800
                // Exact bound = (-400, +500), strictly tighter than old per-slot additive (-300)!
                HotSearchPolicy twoFjDeficitPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    ignoreLongTermRewards: true,
                    paidOptionalSlotMask: 0b0011,
                    paidHealPotionSlotMask: 0b0011,
                    paidFruitJuiceSlotMask: 0b0011,
                    paidSlotMinSpendCenti: [900, 900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice, HotEconomicUpperBounds.HealKindFruitJuice],
                    paidSlotHealParam: [5, 5]);
                bool okTwoFjNode = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 85, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in twoFjDeficitPol, out long vTwoFjNode, out int hTwoFjNode, activeRegenStacks: 0);
                bool okTwoFjPaid = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    60, 85, 0, 0, 1, 0, 0, 0, in twoFjDeficitPol, out long vTwoFjPaid, out int hTwoFjPaid, activeRegenStacks: 0);
                Check(okTwoFjNode && vTwoFjNode == -400 && hTwoFjNode == 500
                    && okTwoFjPaid && vTwoFjPaid == -400 && hTwoFjPaid == 500,
                    $"Suite 7 (Opt3-3a): two FruitJuice(9) at 60/85 with IgnoreLongTermRewards=true MUST bound exactly at (-400,+500) vs old -300; got node=({okTwoFjNode},{vTwoFjNode},{hTwoFjNode}) paid=({okTwoFjPaid},{vTwoFjPaid},{hTwoFjPaid}).");

                // Straddling InitialPlayerMaxHp: 60/88 -> 65/93 reverses 2 MaxHP deficit (+200) + 5 HP (+500) - 900 = -200... wait: H=+500, V=500-900=-400 vs S={} (-200,-200).
                bool okStraddleNode = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 88, 0, 0, 1, potionMask: 0b0010, currentNetPotionCostCenti: 0,
                    allowPaidOptionalPotions: true, in twoFjDeficitPol, out long vStrNode, out int hStrNode, activeRegenStacks: 0);
                bool okStraddlePaid = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    60, 88, 0, 0, 1, potionMask: 0b0010, optionalPaidPotionCount: 0, currentNetPotionCostCenti: 0,
                    in twoFjDeficitPol, out long vStrPaid, out int hStrPaid, activeRegenStacks: 0);
                Check(okStraddleNode && vStrNode == -200 && hStrNode == -200
                    && okStraddlePaid && vStrPaid == -400 && hStrPaid == 500,
                    $"Suite 7 (Opt3-3b): single FruitJuice(9) straddling 60/88->65/93 under IgnoreLongTermRewards=true MUST give Any=(-200,-200) and Paid=(-400,+500); got Any=({okStraddleNode},{vStrNode},{hStrNode}), Paid=({okStraddlePaid},{vStrPaid},{hStrPaid}).");
            }

            // ---- Wave A Opt #3 (4): EntropicBrew / unknown-gen in subset explicitly returns Unbounded until disallowed/resolved ----
            {
                HotSearchPolicy entropicMixPol = new(
                    initialPlayerHp: 80, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0011,
                    paidEntropicBrewSlotMask: 0b0010,
                    paidUnknownGenSlotMask: 0b0010,
                    paidSlotMinSpendCenti: [900, 1800],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone, HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0, 0]);
                bool paidOpen = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in entropicMixPol).IsBounded;
                bool nodeOpen = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    80, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in entropicMixPol, out _, out _, activeRegenStacks: 0);
                bool paidNodeOpen = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                    80, 90, 0, 0, 1, 0, 0, 0, in entropicMixPol, out _, out _, activeRegenStacks: 0);
                // Once maxPotionUses=0 forbids drinking any paid potion (only S={} legal) or allowPaid=false, EntropicBrew is excluded -> bounded!
                bool cappedZero = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    80, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in entropicMixPol, out long vCap0, out int hCap0,
                    activeRegenStacks: 0, currentExplicitPotionCount: 0, maxPotionUses: 0);
                bool zeroTrack = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    80, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: false, in entropicMixPol, out long vZero0, out int hZero0,
                    activeRegenStacks: 0);
                Check(!paidOpen && !nodeOpen && !paidNodeOpen
                    && cappedZero && vCap0 == 0 && hCap0 == 0
                    && zeroTrack && vZero0 == 0 && hZero0 == 0,
                    $"Suite 7 (Opt3-4): EntropicBrew in legal subset MUST return Unbounded, while maxPotionUses=0 / ZeroPaid returns exact (0,0); got open=({paidOpen},{nodeOpen},{paidNodeOpen}), cap0=({cappedZero},{vCap0},{hCap0}), zero=({zeroTrack},{vZero0},{hZero0}).");
            }

            // ---- Wave A Opt #3 (5): RequireAtLeastOne, MaxPotionUses, and >6-slot smooth fallback ----
            {
                HotSearchPolicy reqOnePaidPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                    paidOptionalSlotMask: 0b0011,
                    paidSlotMinSpendCenti: [1800, 900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone, HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0, 0]);
                // ExplicitPotionCount=0: empty set excluded -> must spend cheapest (900) -> (-900, 0)!
                bool reqOk = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in reqOnePaidPol, out long reqV, out int reqH,
                    activeRegenStacks: 0, currentExplicitPotionCount: 0);
                // allowPaid=false or maxPotionUses=0 when ExplicitPotionCount=0 -> Dead!
                bool reqZeroDead = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: false, in reqOnePaidPol, out long reqZV, out _,
                    activeRegenStacks: 0, currentExplicitPotionCount: 0);
                bool reqCapDead = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in reqOnePaidPol, out long reqCV, out _,
                    activeRegenStacks: 0, currentExplicitPotionCount: 0, maxPotionUses: 0);
                // Once ExplicitPotionCount=1, S={} is legal -> (0, 0)!
                bool reqSatOk = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, potionMask: 0b0010, currentNetPotionCostCenti: 900, allowPaidOptionalPotions: true,
                    in reqOnePaidPol, out long reqSatV, out int reqSatH, activeRegenStacks: 0, currentExplicitPotionCount: 1);
                // With a free POTION_SHAPED_ROCK available, RequireAtLeastOne can be satisfied without spending paid slots -> S={} legal (0, 0)!
                HotSearchPolicy reqOneWithRockPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                    paidOptionalSlotMask: 0b0001,
                    zeroCostOptionalPotionCount: 1,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0],
                    zeroCostOptionalSlotMask: 0b0010);
                bool reqRockOk = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, allowPaidOptionalPotions: true, in reqOneWithRockPol, out long reqRockV, out int reqRockH,
                    activeRegenStacks: 0, currentExplicitPotionCount: 0);
                Check(reqOk && reqV == -900 && reqH == 0
                    && reqZeroDead && reqZV == long.MinValue
                    && reqCapDead && reqCV == long.MinValue
                    && reqSatOk && reqSatV == -900 && reqSatH == 0
                    && reqRockOk && reqRockV == 0 && reqRockH == 0,
                    $"Suite 7 (Opt3-5a): RequireAtLeastOne constraints failed: req=({reqOk},{reqV},{reqH}), zeroDead=({reqZeroDead},{reqZV}), capDead=({reqCapDead},{reqCV}), sat=({reqSatOk},{reqSatV},{reqSatH}), rock=({reqRockOk},{reqRockV},{reqRockH}).");

                // MaxPotionUses cap on 2 cheap FruitJuice(+5, cost=1400 -> +100 net each)
                HotSearchPolicy twoCheapFjPol = new(
                    initialPlayerHp: 90, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b0011,
                    paidHealPotionSlotMask: 0b0011,
                    paidFruitJuiceSlotMask: 0b0011,
                    paidSlotMinSpendCenti: [1400, 1400],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice, HotEconomicUpperBounds.HealKindFruitJuice],
                    paidSlotHealParam: [5, 5]);
                bool capUnlim = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, true, in twoCheapFjPol, out long vUnlim, out int hUnlim, activeRegenStacks: 0, currentExplicitPotionCount: 0, maxPotionUses: -1);
                bool capOne = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    90, 90, 0, 0, 1, 0, 0, true, in twoCheapFjPol, out long vCap1, out int hCap1, activeRegenStacks: 0, currentExplicitPotionCount: 0, maxPotionUses: 1);
                Check(capUnlim && vUnlim == 200 && hUnlim == 3000
                    && capOne && vCap1 == 100 && hCap1 == 1500,
                    $"Suite 7 (Opt3-5b): MaxPotionUses cap failed: unlim=({vUnlim},{hUnlim}), cap1=({vCap1},{hCap1}).");

                // >6 paid slots (7-slot belt) smooth fallback at root + uncached exact enumeration once <=6 slots remain!
                HotSearchPolicy sevenSlotPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b111_1111,
                    paidHealPotionSlotMask: 0b011_1111,
                    paidFruitJuiceSlotMask: 0b010_0000,
                    paidSlotMinSpendCenti: [1200, 1200, 1200, 2200, 2200, 1600, 900],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindNone,
                    ],
                    paidSlotHealParam: [20, 20, 20, 5, 5, 5, 0],
                    regenPowerDefId: 1);
                Check(sevenSlotPol.PaidOptionalCompactCount == 0 && sevenSlotPol.PaidSubsetTable.Length == 0,
                    "Suite 7 (Opt3-5c): >6 paid slots must skip root subset table and use smooth fallback.");
                HotTrackUpperBound sevenPaidCeil = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in sevenSlotPol);
                // Brute-force exact optimum for 7 slots at 60/90:
                // Best subset is {Blood0, Blood1, FJ}: maxHp=95, hp=min(95,60+5+19+19)=95 -> +3500 + 1000(MaxHP) + 900(drop) - 4000 = +1400;
                // Wait: {Blood0, Blood1}: maxHp=90, hp=min(90,60+36)=90 -> +3000 + 900 - 2400 = +1500!
                // Fallback relaxation MUST stay bounded and >= exact +1500!
                Check(sevenPaidCeil.IsBounded && sevenPaidCeil.MaxValueCenti >= 1500 && sevenPaidCeil.MaxNetHpDeltaCenti >= 3900,
                    $"Suite 7 (Opt3-5c): 7-slot fallback must be bounded and >= exact (+1500,+3900); got ({sevenPaidCeil.IsBounded},{sevenPaidCeil.MaxValueCenti},{sevenPaidCeil.MaxNetHpDeltaCenti}).");
                // After consuming slots 0 and 1 (5 remaining <= 6: Blood2, Regen3, Regen4, FJ5, Fire6), uncached exact path runs!
                // Remaining best at 60/90 (emptySlots=1, cost=0): {Blood2, FJ5}: maxHp=95, hp=min(95,60+5+19)=84 -> +2400 + 1000 + 900 - 2800 = +1500, H=+4300;
                // {Blood2}: 78/90 -> +1800 + 900 - 1200 = +1500, H=+2700! Exact max_lex = (+1500, +4300)!
                bool okUncached5 = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                    60, 90, 0, 0, emptyPotionSlots: 1, potionMask: 0b000_0011, currentNetPotionCostCenti: 0,
                    allowPaidOptionalPotions: true, in sevenSlotPol, out long vUnc5, out int hUnc5, activeRegenStacks: 0);
                Check(okUncached5 && vUnc5 == 1500 && hUnc5 == 4300,
                    $"Suite 7 (Opt3-5d): 5 remaining slots from 7-slot root MUST run uncached exact subset enumeration -> (+1500,+4300); got ({okUncached5},{vUnc5},{hUnc5}).");
            }

            // ---- Wave A Opt #3 (6): Zero hot-path heap allocation (0 B) across cached <=6, uncached <=6, and >6 fallback ----
            {
                PostCombatRelicHealProfile meat12 = new(6, 12, 50);
                HotRelicTargetEntry meatTarget = new(RelicCounterId.MeatOnTheBone, 0xFF, 1, 1, 1, 1, 0);
                HotSearchPolicy cachedMixedPol = new(
                    initialPlayerHp: 65, initialPlayerMaxHp: 90,
                    postCombatRelicHeal: meat12,
                    effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b1_1111,
                    paidHealPotionSlotMask: 0b0_0111,
                    paidFruitJuiceSlotMask: 0b0_0010,
                    paidSlotMinSpendCenti: [1200, 1600, 2200, 900, 1800],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindNone,
                        HotEconomicUpperBounds.HealKindNone,
                    ],
                    paidSlotHealParam: [20, 5, 5, 0, 0],
                    relicTargets: [meatTarget],
                    regenPowerDefId: 1);
                HotSearchPolicy sevenAllocPol = new(
                    initialPlayerHp: 60, initialPlayerMaxHp: 90,
                    effectivePotionPolicy: SolverPotionPolicy.Smart,
                    paidOptionalSlotMask: 0b111_1111,
                    paidHealPotionSlotMask: 0b000_0111,
                    paidFruitJuiceSlotMask: 0b000_0010,
                    paidSlotMinSpendCenti: [1200, 1600, 2200, 900, 900, 1400, 1800],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindNone,
                        HotEconomicUpperBounds.HealKindNone,
                        HotEconomicUpperBounds.HealKindNone,
                        HotEconomicUpperBounds.HealKindNone,
                    ],
                    paidSlotHealParam: [20, 5, 5, 0, 0, 0, 0],
                    regenPowerDefId: 1);

                // JIT warm-up
                _ = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in cachedMixedPol);
                _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(60, 88, 0, 0, 0, 0, 0, true, in cachedMixedPol, out _, out _, activeRegenStacks: 3, currentExplicitPotionCount: 0, maxPotionUses: 2);
                _ = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(60, 88, 0, 0, 0, 0, 0, 0, in cachedMixedPol, out _, out _, activeRegenStacks: 3, currentExplicitPotionCount: 0, maxPotionUses: 2);
                _ = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in sevenAllocPol);
                _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(60, 88, 0, 0, 1, 0b000_0011, 0, true, in sevenAllocPol, out _, out _, activeRegenStacks: 2);

                long allocBeforeOpt3 = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1000; i++)
                {
                    _ = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in cachedMixedPol);
                    _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(60, 88, 0, 0, 0, 0, 0, true, in cachedMixedPol, out _, out _, activeRegenStacks: 3, currentExplicitPotionCount: 0, maxPotionUses: 2);
                    _ = HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(60, 88, 0, 0, 0, 0, 0, 0, in cachedMixedPol, out _, out _, activeRegenStacks: 3, currentExplicitPotionCount: 0, maxPotionUses: 2);
                    _ = HotEconomicUpperBounds.ComputeStaticPaidCeiling(in sevenAllocPol);
                    _ = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(60, 88, 0, 0, 1, 0b000_0011, 0, true, in sevenAllocPol, out _, out _, activeRegenStacks: 2);
                }
                long allocOpt3 = GC.GetAllocatedBytesForCurrentThread() - allocBeforeOpt3;
                Check(allocOpt3 == 0, $"Suite 7 (Opt3-6): exact potion subset hot path allocated {allocOpt3} managed bytes (expected 0).");
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7Opt4(
                out HotRootBundle forcedHighDmgBundle,
                out HotSearchPolicy forcedHighDmgPol,
                out HotRootBundle paidBlockPotBundle,
                out HotSearchPolicy paidBlockPotPol)
            {
            // ---- Opt4-1: GUARDS-style 36-damage forced EndTurn boundary -> exact -3600 bound, lethal Dead, & L3 prune ----
            {
                HotCardEffectOp[] gOps =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef strike6 = MakeTestCard(1, "STRIKE6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotCardDef defend24 = MakeTestCard(2, "DEFEND24", CardType.Skill, TargetType.Self, cost: 1, block: 24, opStart: 1, opCount: 1);
                HotCardDef kill30 = MakeTestCard(3, "KILL30", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 30, opStart: 0, opCount: 1);
                HotRules gRules = BuildRichSyntheticRules([null!, strike6, defend24, kill30], gOps, [null!], [null!], enemyDamage: 36, baseMaxEnergy: 1, baseHandDraw: 1);
                HotSearchPolicy gPol = new(80, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled);

                // Direct forced-boundary check: 0 energy, 1-cost Strike in hand -> ONLY legal action is EndTurn -> eats 36 dmg (-3600)!
                CombatHotState exposedState = MakeBaseState(80, 90, enemyHp: 30, energy: 0);
                HotPiles.AddCard(ref exposedState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref exposedState, new HotCard { CardDefId = 3, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);

                Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                        in exposedState, null, gRules, in gPol,
                        allowPaidInContinuation: false, allowFreeInContinuation: false,
                        allowForcedInContinuation: false, canUseMoreExplicitPotions: false),
                    "Suite 7 (Opt4-1): 0-energy state with only 1-cost card MUST be detected as forced EndTurn boundary.");

                // Old static upper bound is 0 (cannot prune against -1200 incumbent!)
                HotIncumbentBound incMinus1200 = HotIncumbentBound.None;
                HotRouteKey winMinus1200 = MakeCleanWinKey(-1200, 0, projectedBattleHpLost: 12, endTurn: 2);
                Check(HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus1200, in winMinus1200, in gPol),
                    "Suite 7 (Opt4-1): -1200 incumbent must register.");
                HotFastSummary exposedSummary = HotEvaluator.ExtractStage1(in exposedState, in gPol);
                Check(!HotEvaluator.IsPrunedByCertifiedIncumbent(in exposedSummary, 0, 0, 0, in incMinus1200, in gPol, 0, allowPaidOptionalPotions: false),
                    "Suite 7 (Opt4-1): baseline static upper bound (0) cannot prune 80/90 exposed node before EndTurn.");

                CombatHotState baseBuf = default, workBuf = default;
                HotExecScratch fScratch = new();
                HotChoiceSelection[] fOptBuf = new HotChoiceSelection[128];
                HotChoicePrefix[] fLayerA = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotChoicePrefix[] fLayerB = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotForcedEndTurnConstraintKey zKey = new(0, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);

                HotTrackUpperBound forced36 = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in exposedState, null, gRules, in gPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(forced36.IsBounded && !forced36.IsDead
                    && forced36.MaxValueCenti == -3600 && forced36.MaxNetHpDeltaCenti == -3600
                    && forced36.MinProjectedBattleHpLost == 36 && forced36.MinCombatEndedTurn == 2,
                    $"Suite 7 (Opt4-1): expected exact (-3600,-3600,hpLost=36,turn=2), got (b={forced36.IsBounded},dead={forced36.IsDead},V={forced36.MaxValueCenti},H={forced36.MaxNetHpDeltaCenti},hp={forced36.MinProjectedBattleHpLost},t={forced36.MinCombatEndedTurn}).");
                Check(HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in forced36, 0, 0, in incMinus1200, in gPol, allowPaidOptionalPotions: false),
                    "Suite 7 (Opt4-1): -3600 forced-EndTurn bound MUST immediately prune against -1200 incumbent.");

                HotIncumbentBound incMinus4000 = HotIncumbentBound.None;
                HotRouteKey winMinus4000 = MakeCleanWinKey(-4000, 0, projectedBattleHpLost: 40, endTurn: 2);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus4000, in winMinus4000, in gPol);
                Check(!HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in forced36, 0, 0, in incMinus4000, in gPol, allowPaidOptionalPotions: false),
                    "Suite 7 (Opt4-1): -3600 forced-EndTurn bound MUST NOT prune against worse -4000 incumbent.");

                // Lethal forced EndTurn (30 HP vs 36 incoming -> Dead!)
                CombatHotState lethalState = exposedState;
                lethalState.Player.CurrentHp = 30;
                HotTrackUpperBound forcedDead = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in lethalState, null, gRules, in gPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(forcedDead.IsDead
                    && HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in forcedDead, 0, 0, in incMinus4000, in gPol, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt4-1): lethal forced EndTurn MUST return Dead and prune against any clean incumbent (got b={forcedDead.IsBounded}, dead={forcedDead.IsDead}).");

                // End-to-end beam pass: Hand=[STRIKE6 (cost 1 -> 0 energy, eats 36 dmg!), DEFEND24 (cost 1 -> blocks 24, eats 12 dmg!)], Draw=[KILL30]
                // Seeded with -2000 incumbent (or via DEFEND24 line): STRIKE6 child MUST be pruned immediately by forced-EndTurn lookahead!
                CombatHotState fightState = MakeBaseState(80, 90, enemyHp: 30, energy: 1);
                HotPiles.AddCard(ref fightState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref fightState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref fightState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                forcedHighDmgBundle = new HotRootBundle(gRules, fightState, null);
                forcedHighDmgPol = gPol;

                HotIncumbentBound seed2000 = HotIncumbentBound.None;
                HotRouteKey seedWin2000 = MakeCleanWinKey(-2000, 0, projectedBattleHpLost: 20, endTurn: 2);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref seed2000, in seedWin2000, in gPol);
                HotPassOutcome gPass = RunPassCustom(
                    forcedHighDmgBundle, in gPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    seedIncumbent: seed2000);
                Check(gPass.HasVictory && gPass.BestKey.ProjectedBattleHpLost == 12 && gPass.Stats.ForcedEndTurnPrunes > 0,
                    $"Suite 7 (Opt4-1): GUARDS-style pass MUST trigger ForcedEndTurnPrunes>0 on exposed 36-dmg branch and win at 12 dmg (got won={gPass.HasVictory}, hpLost={gPass.BestKey.ProjectedBattleHpLost}, fPrunes={gPass.Stats.ForcedEndTurnPrunes}).");
            }

            // ---- Opt4-2: Poison suicide & Thorns counter-kill during EndTurn MUST NOT be falsely pruned ----
            {
                HotPowerDef poisonPow = MakeSyntheticPowerDef(1, HotPowerId.PoisonPower, HotPowerDomain.Core, "POISON_POWER", PowerType.Debuff, HotHookMask.AfterSideTurnStart);
                HotPowerDef thornsPow = MakeSyntheticPowerDef(2, HotPowerId.ThornsPower, HotPowerDomain.Core, "THORNS_POWER", PowerType.Buff, HotHookMask.BeforeDamageReceived);
                HotCardDef dummyCard = MakeTestCard(1, "DUMMY1", CardType.Skill, TargetType.Self, cost: 1);
                HotRules ptRules = BuildRichSyntheticRules([null!, dummyCard], [], [null!, poisonPow, thornsPow], [null!], enemyDamage: 36, baseMaxEnergy: 1, baseHandDraw: 1);
                HotSearchPolicy ptPol = new(80, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled);

                CombatHotState baseBuf = default, workBuf = default;
                HotExecScratch fScratch = new();
                HotChoiceSelection[] fOptBuf = new HotChoiceSelection[128];
                HotChoicePrefix[] fLayerA = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotChoicePrefix[] fLayerB = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotForcedEndTurnConstraintKey zKey = new(0, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);

                // 2a: Enemy (10 HP, intends 36) has 10 Poison -> dies at Enemy Turn Start with 0 player HP lost!
                CombatHotState poisonState = MakeBaseState(80, 90, enemyHp: 10, energy: 0);
                HotPiles.AddCard(ref poisonState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                poisonState.PowerCount = 1;
                poisonState.Powers[0] = new HotPower { OwnerSlot = 3, PowerDefId = 1, Amount = 10 };
                poisonState.ActiveHookMask = (ulong)HotHookMask.AfterSideTurnStart;

                HotTrackUpperBound poisonBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in poisonState, null, ptRules, in ptPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                HotIncumbentBound incZero = HotIncumbentBound.None;
                HotRouteKey winZero = MakeCleanWinKey(0, 0, projectedBattleHpLost: 0, endTurn: 1);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incZero, in winZero, in ptPol);
                Check(poisonBound.IsBounded && !poisonBound.IsDead
                    && poisonBound.MaxValueCenti == 0 && poisonBound.MaxNetHpDeltaCenti == 0
                    && poisonBound.MinProjectedBattleHpLost == 0 && poisonBound.MinCombatEndedTurn == 1
                    && !HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in poisonBound, 0, 0, in incZero, in ptPol, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt4-2a): lethal Poison EndTurn victory MUST yield V=0/H=0/turn=1 and MUST NOT prune (got b={poisonBound.IsBounded}, dead={poisonBound.IsDead}, V={poisonBound.MaxValueCenti}, hp={poisonBound.MinProjectedBattleHpLost}, t={poisonBound.MinCombatEndedTurn}).");

                // 2b: Player has 26 Block + 15 Thorns vs 10-HP enemy hitting for 36 -> takes 10 dmg, Thorns counter-kills for Turn-1 Victory (-1000)!
                CombatHotState thornsState = MakeBaseState(80, 90, enemyHp: 10, energy: 0);
                thornsState.Player.Block = 26;
                HotPiles.AddCard(ref thornsState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                thornsState.PowerCount = 1;
                thornsState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 2, Amount = 15 };
                thornsState.ActiveHookMask = (ulong)HotHookMask.BeforeDamageReceived;

                HotTrackUpperBound thornsBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in thornsState, null, ptRules, in ptPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                HotIncumbentBound incMinus2000 = HotIncumbentBound.None;
                HotRouteKey winMinus2000 = MakeCleanWinKey(-2000, 0, projectedBattleHpLost: 20, endTurn: 1);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus2000, in winMinus2000, in ptPol);
                HotIncumbentBound incMinus500 = HotIncumbentBound.None;
                HotRouteKey winMinus500 = MakeCleanWinKey(-500, 0, projectedBattleHpLost: 5, endTurn: 1);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref incMinus500, in winMinus500, in ptPol);
                Check(thornsBound.IsBounded && !thornsBound.IsDead
                    && thornsBound.MaxValueCenti == -1000 && thornsBound.MaxNetHpDeltaCenti == -1000
                    && thornsBound.MinProjectedBattleHpLost == 10 && thornsBound.MinCombatEndedTurn == 1
                    && !HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in thornsBound, 0, 0, in incMinus2000, in ptPol, allowPaidOptionalPotions: false)
                    && HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in thornsBound, 0, 0, in incMinus500, in ptPol, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt4-2b): Thorns counter-kill MUST reflect exact -1000 victory (got V={thornsBound.MaxValueCenti}, hp={thornsBound.MinProjectedBattleHpLost}, t={thornsBound.MinCombatEndedTurn}).");

                // 2c: With BurningBlood(+6) post-combat heal, the same Thorns counter-kill yields -400 > -500 -> MUST NOT prune!
                HotSearchPolicy thornsBbPol = new(80, 90, postCombatRelicHeal: new PostCombatRelicHealProfile(6, 0, 0), effectivePotionPolicy: SolverPotionPolicy.Disabled);
                HotTrackUpperBound thornsBbBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in thornsState, null, ptRules, in thornsBbPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(thornsBbBound.IsBounded && thornsBbBound.MaxValueCenti == -400
                    && !HotEvaluator.IsBoundPrunedByCertifiedIncumbent(in thornsBbBound, 0, 0, in incMinus500, in thornsBbPol, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt4-2c): Thorns counter-kill with BurningBlood(+6) MUST yield -400 and NOT prune against -500 (got V={thornsBbBound.MaxValueCenti}).");
            }

            // ---- Opt4-3: Paid BlockPotion counterexample protection (MUST NOT apply EndTurn-only lookahead on Paid track!) ----
            {
                HotCardEffectOp[] bpOps =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef strike10 = MakeTestCard(1, "STRIKE10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1);
                HotCardDef weakDef2 = MakeTestCard(2, "WEAK_DEF2", CardType.Skill, TargetType.Self, cost: 1, block: 2, opStart: 1, opCount: 1);
                HotCardDef finish20 = MakeTestCard(3, "FINISH20", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 20, opStart: 0, opCount: 1);
                HotPotionDef blockPot = MakeTestPotion(1, HotCustomPotionId.BlockPotion, "BLOCK_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 12);
                HotPotionDef rockPot = MakeTestPotion(2, HotCustomPotionId.PotionShapedRock, "POTION_SHAPED_ROCK", PotionRarity.Token, TargetType.AnyEnemy, primaryValue: 15);
                HotRules bpRules = BuildRichSyntheticRules([null!, strike10, weakDef2, finish20], bpOps, [null!], [null!, blockPot, rockPot], enemyDamage: 36, baseMaxEnergy: 1, baseHandDraw: 1);

                HotSearchPolicy bpPol = new(
                    80, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                    paidSlotHealParam: [0],
                    potionCarryHp: [0, 9, 0]);

                // 0-energy state holding BlockPotion in slot 0:
                // - Paid track (allowPaid=true): MUST NOT be forced turn boundary (BlockPotion blocks 12 -> net -3300 > -3600)!
                // - ZeroPaid track (allowPaid=false): IS forced turn boundary (paid potion forbidden -> eats 36 dmg -> -3600)!
                CombatHotState potExposed = MakeBaseState(80, 90, enemyHp: 20, energy: 0, potionSlots: 1);
                potExposed.Potions[0] = 1; // BlockPotion
                HotPiles.AddCard(ref potExposed, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);

                Check(!HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                        in potExposed, null, bpRules, in bpPol,
                        allowPaidInContinuation: true, allowFreeInContinuation: true,
                        allowForcedInContinuation: false, canUseMoreExplicitPotions: true),
                    "Suite 7 (Opt4-3): Paid track with usable BlockPotion MUST NEVER be treated as a forced EndTurn boundary!");
                Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                        in potExposed, null, bpRules, in bpPol,
                        allowPaidInContinuation: false, allowFreeInContinuation: true,
                        allowForcedInContinuation: false, canUseMoreExplicitPotions: true),
                    "Suite 7 (Opt4-3): ZeroPaid track with only a paid BlockPotion IS a forced EndTurn boundary.");

                // Free potion (POTION_SHAPED_ROCK) MUST prevent forced-EndTurn when allowFree=true, and allow it when maxPotionUses=0 (allowFree=false)!
                CombatHotState rockExposed = MakeBaseState(80, 90, enemyHp: 15, energy: 0, potionSlots: 1);
                rockExposed.Potions[0] = 2; // PotionShapedRock
                HotPiles.AddCard(ref rockExposed, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                Check(!HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                        in rockExposed, null, bpRules, in bpPol,
                        allowPaidInContinuation: false, allowFreeInContinuation: true,
                        allowForcedInContinuation: false, canUseMoreExplicitPotions: true),
                    "Suite 7 (Opt4-3): ZeroPaid track with usable POTION_SHAPED_ROCK MUST NOT be forced EndTurn boundary.");
                Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                        in rockExposed, null, bpRules, in bpPol,
                        allowPaidInContinuation: false, allowFreeInContinuation: false,
                        allowForcedInContinuation: false, canUseMoreExplicitPotions: false),
                    "Suite 7 (Opt4-3): strict 0-potion track forbids POTION_SHAPED_ROCK so forced EndTurn boundary applies.");

                // End-to-end Paid fight: Enemy 20 HP dealing 36; Hand=[STRIKE10 (cost 1), WEAK_DEF2 (cost 1)], Draw=[FINISH20], Belt=[BlockPotion(12 block, cost 9)].
                // Every 0-potion 0-energy child at depth 0 eats >= 34 dmg (STRIKE10 -> -3600, WEAK_DEF2 -> -3400), BOTH strictly worse than a -3200 seed incumbent!
                // Best Paid line: WEAK_DEF2 (now 0 energy, 2 Block!) -> drink BlockPotion (+12 Block = 14 Block) -> EndTurn takes 22 dmg -> Turn 2 FINISH20 -> V = -2200 - 900 = -3100 > -3200!
                // If Paid track falsely applied EndTurn-only lookahead to the 0-energy children, BOTH children would be pruned (< -3200) and the optimal -3100 win would be lost!
                CombatHotState bpFight = MakeBaseState(80, 90, enemyHp: 20, energy: 1, potionSlots: 1);
                bpFight.Potions[0] = 1; // BlockPotion
                HotPiles.AddCard(ref bpFight, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref bpFight, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref bpFight, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                paidBlockPotBundle = new HotRootBundle(bpRules, bpFight, null);
                paidBlockPotPol = bpPol;

                HotIncumbentBound inc3200 = HotIncumbentBound.None;
                HotRouteKey win3200 = MakeCleanWinKey(-3200, 0, projectedBattleHpLost: 32, endTurn: 2);
                HotEvaluator.TryUpdateCertifiedIncumbent(ref inc3200, in win3200, in bpPol);
                HotPassOutcome bpPaidOut = RunPassCustom(
                    paidBlockPotBundle, in bpPol, [9],
                    allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                    seedIncumbent: inc3200);
                long bpPaidV = (long)bpPaidOut.BestKey.NetPersistentHpDeltaCenti - bpPaidOut.BestKey.NetPotionOpportunityCostCenti;
                Check(bpPaidOut.HasVictory && bpPaidV == -3100 && bpPaidOut.BestKey.OptionalPaidPotionCount == 1,
                    $"Suite 7 (Opt4-3): Paid pass MUST preserve 0-energy BlockPotion line and win at V=-3100 (got won={bpPaidOut.HasVictory}, V={bpPaidV}, paid={bpPaidOut.BestKey.OptionalPaidPotionCount}).");
            }

            // ---- Opt4-4: Next-turn Setup multi-choice upper envelope Join (<=8) + overflow (>8) safe fallback ----
            {
                HotCardEffectOp[] setupOps =
                [
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.LiteralAmount, arg0: 10),
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.LiteralAmount, arg0: 5),
                ];
                HotCardDef slyHurt10 = MakeTestCard(1, "SLY_HURT10", CardType.Skill, TargetType.Self, cost: 1, opStart: 0, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                HotCardDef slyHurt5 = MakeTestCard(2, "SLY_HURT5", CardType.Skill, TargetType.Self, cost: 1, opStart: 1, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                HotCardDef plainCard = MakeTestCard(3, "PLAIN_SKILL", CardType.Skill, TargetType.Self, cost: 1);
                HotPowerDef toolsPow = MakeSyntheticPowerDef(1, HotPowerId.ToolsOfTheTradePower, HotPowerDomain.Core, "TOOLS_OF_THE_TRADE_POWER", PowerType.Buff, HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart);
                HotRules setupRules = BuildRichSyntheticRules([null!, slyHurt10, slyHurt5, plainCard], setupOps, [null!, toolsPow], [null!], enemyDamage: 12, baseMaxEnergy: 1, baseHandDraw: 2);
                HotSearchPolicy setupPol = new(80, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled);

                CombatHotState baseBuf = default, workBuf = default;
                HotExecScratch fScratch = new();
                HotChoiceSelection[] fOptBuf = new HotChoiceSelection[128];
                HotChoicePrefix[] fLayerA = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotChoicePrefix[] fLayerB = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotForcedEndTurnConstraintKey zKey = new(0, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);

                // 4a: 3 Turn-2 Setup choices (discard SLY_HURT10 -> -2200, discard SLY_HURT5 -> -1700, discard PLAIN -> -1200) -> upper envelope MUST be -1200!
                CombatHotState envState = MakeBaseState(80, 90, enemyHp: 30, energy: 0);
                envState.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                envState.PowerCount = 1;
                envState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 1 };
                envState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart);
                HotPiles.AddCard(ref envState, new HotCard { CardDefId = 3, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref envState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref envState, new HotCard { CardDefId = 2, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 1);
                HotPiles.AddCard(ref envState, new HotCard { CardDefId = 3, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 2);

                HotTrackUpperBound envBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in envState, null, setupRules, in setupPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(envBound.IsBounded && !envBound.IsDead
                    && envBound.MaxValueCenti == -1200 && envBound.MaxNetHpDeltaCenti == -1200
                    && envBound.MinProjectedBattleHpLost == 12 && envBound.MinCombatEndedTurn == 2,
                    $"Suite 7 (Opt4-4a): 3-branch Setup upper envelope MUST pick loosest branch (-1200,hp=12,t=2), got (b={envBound.IsBounded},V={envBound.MaxValueCenti},hp={envBound.MinProjectedBattleHpLost},t={envBound.MinCombatEndedTurn}).");

                // 4b: All 3 cards are SLY_HURT10 -> every single Setup choice eats 12+10=22 dmg -> envelope tightens to -2200!
                CombatHotState allHurtState = MakeBaseState(80, 90, enemyHp: 30, energy: 0);
                allHurtState.Counters[(int)HotCounterSlot.BaseHandDraw] = 2;
                allHurtState.PowerCount = 1;
                allHurtState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 1 };
                allHurtState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart);
                HotPiles.AddCard(ref allHurtState, new HotCard { CardDefId = 3, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                for (int i = 0; i < 3; i++)
                    HotPiles.AddCard(ref allHurtState, new HotCard { CardDefId = 1, CardUid = (ushort)(2 + i), BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, i);
                HotTrackUpperBound allHurtBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in allHurtState, null, setupRules, in setupPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(allHurtBound.IsBounded && allHurtBound.MaxValueCenti == -2200 && allHurtBound.MinProjectedBattleHpLost == 22,
                    $"Suite 7 (Opt4-4b): uniform 3-branch Setup MUST tighten envelope to -2200, got (b={allHurtBound.IsBounded},V={allHurtBound.MaxValueCenti},hp={allHurtBound.MinProjectedBattleHpLost}).");

                // 4c: 9 distinct Turn-2 Setup choices (> 8 cap) -> MUST safely abort and return Unbounded!
                HotCardDef[] nineCards = new HotCardDef[10];
                for (int i = 1; i <= 9; i++)
                    nineCards[i] = MakeTestCard((ushort)i, $"PLAIN_SKILL_{i}", CardType.Skill, TargetType.Self, cost: 1);
                HotRules overflowRules = BuildRichSyntheticRules(nineCards, [], [null!, toolsPow], [null!], enemyDamage: 12, baseMaxEnergy: 1, baseHandDraw: 8);
                CombatHotState overflowState = MakeBaseState(80, 90, enemyHp: 30, energy: 0);
                overflowState.Counters[(int)HotCounterSlot.BaseHandDraw] = 8;
                overflowState.PowerCount = 1;
                overflowState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 1 };
                overflowState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart);
                HotPiles.AddCard(ref overflowState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                for (int i = 0; i < 9; i++)
                    HotPiles.AddCard(ref overflowState, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(2 + i), BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, i);
                HotTrackUpperBound overflowBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in overflowState, null, overflowRules, in setupPol, in zKey,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(!overflowBound.IsBounded,
                    $"Suite 7 (Opt4-4c): >8 Setup choices MUST safely fall back to Unbounded (got IsBounded={overflowBound.IsBounded}, V={overflowBound.MaxValueCenti}).");
            }

            // ---- Opt4-5: Cache hit vs miss bit-exact parity, PackedEquals/Cold/ConstraintKey collision guard, & 0 B hot-path alloc ----
            {
                HotCardDef dummy1 = MakeTestCard(1, "DUMMY1", CardType.Skill, TargetType.Self, cost: 1);
                HotRules cRules = BuildRichSyntheticRules([null!, dummy1], [], [null!], [null!], enemyDamage: 36, baseMaxEnergy: 1, baseHandDraw: 1);
                HotSearchPolicy cPolA = new(80, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled);
                HotSearchPolicy cPolB = new(80, 90, postCombatRelicHeal: new PostCombatRelicHealProfile(6, 0, 0), effectivePotionPolicy: SolverPotionPolicy.Disabled);

                CombatHotState stA = MakeBaseState(80, 90, enemyHp: 30, energy: 0);
                HotPiles.AddCard(ref stA, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                CombatHotState stB = stA;
                stB.Player.Block = 10; // takes 26 instead of 36!

                byte[] packA = new byte[HotLimits.MaxPackedStateBytes];
                byte[] packB = new byte[HotLimits.MaxPackedStateBytes];
                HotColdSidecar? coldNull = null;
                HotColdSidecar cold1 = new(MonsterLogs: [new(0, [1])]);
                HotColdSidecar cold2 = new(MonsterLogs: [new(0, [2])]);
                int lenA = HotStatePacker.Pack(ref stA, ref coldNull, packA, canonicalize: true);
                int lenB = HotStatePacker.Pack(ref stB, ref coldNull, packB, canonicalize: true);
                HotHash128 hashA = HotHash.ComputeHash(packA.AsSpan(0, lenA), null);
                HotHash128 hashB = HotHash.ComputeHash(packB.AsSpan(0, lenB), null);

                using HotForcedEndTurnBoundCache cache = new();
                byte pidA = cache.ResolvePolicyId(cRules, in cPolA);
                byte pidB = cache.ResolvePolicyId(cRules, in cPolB);
                Check(pidA != pidB && cache.ResolvePolicyId(cRules, in cPolA) == pidA,
                    "Suite 7 (Opt4-5): distinct policies MUST resolve distinct PolicyIds and identical policy MUST reuse same PolicyId.");

                CombatHotState baseBuf = default, workBuf = default;
                HotExecScratch fScratch = new();
                HotChoiceSelection[] fOptBuf = new HotChoiceSelection[128];
                HotChoicePrefix[] fLayerA = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                HotChoicePrefix[] fLayerB = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];

                HotForcedEndTurnConstraintKey keyA = new(pidA, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);
                HotForcedEndTurnConstraintKey keyA_diffCost = new(pidA, 0, 0, 0, 0, 900, HotForcedEndTurnTrackFlags.None);
                HotForcedEndTurnConstraintKey keyA_diffFlags = new(pidA, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.AllowPaidInContinuation);
                HotForcedEndTurnConstraintKey keyA_diffPol = new(pidB, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);

                HotTrackUpperBound missBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                    in stA, null, cRules, in cPolA, in keyA,
                    ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                Check(cache.TryInsert(in hashA, packA.AsSpan(0, lenA), null, in keyA, in missBound),
                    "Suite 7 (Opt4-5): cache insert MUST succeed.");
                Check(cache.TryGet(in hashA, packA.AsSpan(0, lenA), null, in keyA, out HotTrackUpperBound hitBound)
                    && hitBound.IsBounded == missBound.IsBounded
                    && hitBound.MaxValueCenti == missBound.MaxValueCenti
                    && hitBound.MaxNetHpDeltaCenti == missBound.MaxNetHpDeltaCenti
                    && hitBound.MinProjectedBattleHpLost == missBound.MinProjectedBattleHpLost
                    && hitBound.MinProjectedBattlePotions == missBound.MinProjectedBattlePotions
                    && hitBound.MinCombatEndedTurn == missBound.MinCombatEndedTurn
                    && hitBound.MinEnemyHp == missBound.MinEnemyHp
                    && hitBound.MaxVictoryScore == missBound.MaxVictoryScore,
                    "Suite 7 (Opt4-5): cache HIT MUST match cache MISS bit-for-bit.");

                // Simulated 128-bit hash collision (passing hashA with packB or different Cold or different ConstraintKey!) MUST MISS!
                Check(!cache.TryGet(in hashA, packB.AsSpan(0, lenB), null, in keyA, out _),
                    "Suite 7 (Opt4-5): simulated 128-bit hash collision with different packed bytes MUST miss via PackedEquals.");
                Check(!cache.TryGet(in hashA, packA.AsSpan(0, lenA), cold1, in keyA, out _),
                    "Suite 7 (Opt4-5): different Cold sidecar MUST miss via PackedEquals.");
                Check(!cache.TryGet(in hashA, packA.AsSpan(0, lenA), null, in keyA_diffCost, out _),
                    "Suite 7 (Opt4-5): different NetPotionCostCenti MUST miss.");
                Check(!cache.TryGet(in hashA, packA.AsSpan(0, lenA), null, in keyA_diffFlags, out _),
                    "Suite 7 (Opt4-5): different TrackFlags MUST miss.");
                Check(!cache.TryGet(in hashA, packA.AsSpan(0, lenA), null, in keyA_diffPol, out _),
                    "Suite 7 (Opt4-5): different PolicyId MUST miss.");

                // Cold sidecar equality isolation (cold1 vs cold2)
                HotHash128 hashCold1 = HotHash.ComputeHash(packA.AsSpan(0, lenA), cold1);
                Check(cache.TryInsert(in hashCold1, packA.AsSpan(0, lenA), cold1, in keyA, in missBound)
                    && cache.TryGet(in hashCold1, packA.AsSpan(0, lenA), cold1, in keyA, out _)
                    && !cache.TryGet(in hashCold1, packA.AsSpan(0, lenA), cold2, in keyA, out _),
                    "Suite 7 (Opt4-5): exact Cold sidecar equality MUST distinguish cold1 from cold2 even under forced hash match.");

                // Hot-path 0 B managed allocation verification (warm up once, then assert 0 B across 100 iterations!)
                _ = HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(in stA, null, cRules, in cPolA, false, false, false, false);
                _ = HotForcedEndTurnBoundEngine.ComputeUncached(in stA, null, cRules, in cPolA, in keyA, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                _ = cache.TryGet(in hashA, packA.AsSpan(0, lenA), null, in keyA, out _);
                _ = HotForcedEndTurnBoundEngine.PolicyBoundsEqual(in cPolA, in cPolA);

                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int iter = 0; iter < 100; iter++)
                {
                    bool isBoundary = HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(in stA, null, cRules, in cPolA, false, false, false, false);
                    int pLen = HotStatePacker.Pack(ref stA, ref coldNull, packA, canonicalize: true);
                    HotHash128 pHash = HotHash.ComputeHash(packA.AsSpan(0, pLen), null);
                    bool got = cache.TryGet(in pHash, packA.AsSpan(0, pLen), null, in keyA, out HotTrackUpperBound cachedB);
                    HotTrackUpperBound freshB = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in stA, null, cRules, in cPolA, in keyA, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    if (!isBoundary || !got || cachedB.MaxValueCenti != freshB.MaxValueCenti)
                        throw new InvalidOperationException("Suite 7 (Opt4-5): unexpected mismatch during 0 B allocation loop.");
                }
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                Check(allocDelta == 0,
                    $"Suite 7 (Opt4-5): forced-EndTurn boundary check + pack + hash + cache hit + real-kernel lookahead MUST allocate 0 B on hot path, got {allocDelta} B.");
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7Rc109Astra3P1()
            {
                // ---- RC109 Astra P1-1: Multi-discard Sly ordering in ToolsOfTheTrade & HotForcedEndTurnBoundCache ----
                {
                    HotCardEffectOp[] slyOps =
                    [
                        new HotCardEffectOp(HotCardOpKind.AttackAll, HotCardOpFlags.UseCardDamage),
                        new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                    ];
                    HotCardDef flickFlack = MakeTestCard(1, "FLICK_FLACK", CardType.Attack, TargetType.AllEnemies, cost: 1, damage: 4, opStart: 0, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                    HotCardDef flickFlackPlus = MakeTestCard(2, "FLICK_FLACK_PLUS", CardType.Attack, TargetType.AllEnemies, cost: 1, damage: 5, opStart: 0, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                    HotCardDef untouchable = MakeTestCard(3, "UNTOUCHABLE", CardType.Skill, TargetType.Self, cost: 1, block: 6, opStart: 1, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                    HotCardDef plainCost2 = MakeTestCard(4, "PLAIN_COST2", CardType.Skill, TargetType.Self, cost: 2);
                    HotPowerDef toolsPow = MakeSyntheticPowerDef(1, HotPowerId.ToolsOfTheTradePower, HotPowerDomain.Silent, "TOOLS_OF_THE_TRADE_POWER", PowerType.Buff, HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart);
                    HotPowerDef thornsPow = MakeSyntheticPowerDef(2, HotPowerId.ThornsPower, HotPowerDomain.Core, "THORNS_POWER", PowerType.Buff, HotHookMask.BeforeDamageReceived);
                    HotPowerDef poisonPow = MakeSyntheticPowerDef(3, HotPowerId.PoisonPower, HotPowerDomain.Core, "POISON_POWER", PowerType.Debuff, HotHookMask.AfterSideTurnStart);
                    HotRules slyRules = BuildRichSyntheticRules(
                        [null!, flickFlack, flickFlackPlus, untouchable, plainCost2],
                        slyOps,
                        [null!, toolsPow, thornsPow, poisonPow],
                        [null!],
                        enemyDamage: 0,
                        baseMaxEnergy: 1,
                        baseHandDraw: 1);
                    HotSearchPolicy slyPol = new(4, 80, effectivePotionPolicy: SolverPotionPolicy.Disabled);

                    // Turn 1: Player 4 HP, 2 stacks ToolsOfTheTrade, 0 energy, unplayable cost-2 card in hand;
                    // Enemy 15 HP with 5 Thorns + 10 Poison (takes 10 Poison at Turn 1 Enemy Start -> 5 HP, 9 Poison; fatal on Turn 2 Enemy Start).
                    // Turn 2 draws [Flick Flack (lowest UID), Flick Flack+ (mid UID), Untouchable (highest UID)] (1 base + 2 Tools = 3 cards) and must discard 2.
                    // Ascending-only UID pairs ALL fire Flick Flack before Untouchable -> 5 Thorns kills 4 HP player.
                    // Legal reverse order (Untouchable -> Flick Flack) gains 6 Block first, absorbs 5 Thorns, preserves 4 HP, and wins via Poison next turn!
                    CombatHotState slyState = MakeBaseState(4, 80, enemyHp: 15, energy: 0);
                    slyState.Counters[(int)HotCounterSlot.BaseHandDraw] = 1;
                    slyState.PowerCount = 3;
                    slyState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 2 }; // ToolsOfTheTrade(2)
                    slyState.Powers[1] = new HotPower { OwnerSlot = 3, PowerDefId = 2, Amount = 5 }; // Enemy Thorns(5)
                    slyState.Powers[2] = new HotPower { OwnerSlot = 3, PowerDefId = 3, Amount = 10 }; // Enemy Poison(10)
                    slyState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart | HotHookMask.BeforeDamageReceived);
                    HotPiles.AddCard(ref slyState, new HotCard { CardDefId = 4, CardUid = 10, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                    HotPiles.AddCard(ref slyState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 0);
                    HotPiles.AddCard(ref slyState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 1);
                    HotPiles.AddCard(ref slyState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 2);

                    CombatHotState baseBuf = default, workBuf = default;
                    HotExecScratch fScratch = new();
                    HotChoiceSelection[] fOptBuf = new HotChoiceSelection[128];
                    HotChoicePrefix[] fLayerA = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                    HotChoicePrefix[] fLayerB = new HotChoicePrefix[HotForcedEndTurnBoundEngine.MaxLookaheadChoiceQueue];
                    HotForcedEndTurnConstraintKey zKey = new(0, 0, 0, 0, 0, 0, HotForcedEndTurnTrackFlags.None);

                    Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                            in slyState, null, slyRules, in slyPol, false, false, false, false),
                        "RC109 P1-1: Turn-1 0-energy ToolsOfTheTrade state must be a forced EndTurn boundary.");
                    HotTrackUpperBound slyBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in slyState, null, slyRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(slyBound.IsBounded && !slyBound.IsDead && slyBound.MinProjectedBattleHpLost == 0,
                        $"RC109 P1-1: HotForcedEndTurnBoundCache MUST enumerate reverse Sly order (Untouchable->FlickFlack) and NOT return Dead (got b={slyBound.IsBounded}, dead={slyBound.IsDead}, hp={slyBound.MinProjectedBattleHpLost}).");

                    // Full search with active certified incumbent MUST NOT prune Turn 1 and MUST find the 4 HP surviving win!
                    HotIncumbentBound worseInc = HotIncumbentBound.None;
                    HotRouteKey worseWin = MakeCleanWinKey(-300, 0, projectedBattleHpLost: 3, endTurn: 4);
                    HotEvaluator.TryUpdateCertifiedIncumbent(ref worseInc, in worseWin, in slyPol);
                    HotPassOutcome slyPass = RunPassCustom(
                        new HotRootBundle(slyRules, slyState, null), in slyPol, [],
                        allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                        seedIncumbent: worseInc);
                    Check(slyPass.HasVictory && slyPass.BestKey.Survives && slyPass.BestKey.PlayerHp == 4 && slyPass.BestKey.ProjectedBattleHpLost == 0,
                        $"RC109 P1-1: search MUST find 4 HP surviving victory via Untouchable->FlickFlack (got won={slyPass.HasVictory}, surv={slyPass.BestKey.Survives}, hp={slyPass.BestKey.PlayerHp}, lost={slyPass.BestKey.ProjectedBattleHpLost}).");

                    // >8 ordered permutations (4 distinct cards pick 2 => P(4,2) = 12 > 8) MUST strictly return Unbounded!
                    HotRules slyOverflowRules = BuildRichSyntheticRules(
                        [null!, flickFlack, flickFlackPlus, untouchable, plainCost2],
                        slyOps,
                        [null!, toolsPow, thornsPow, poisonPow],
                        [null!],
                        enemyDamage: 0,
                        baseMaxEnergy: 1,
                        baseHandDraw: 2);
                    CombatHotState slyOverflow = slyState;
                    slyOverflow.Counters[(int)HotCounterSlot.BaseHandDraw] = 2; // 2 + 2 = 4 cards drawn on Turn 2
                    HotPiles.AddCard(ref slyOverflow, new HotCard { CardDefId = 4, CardUid = 4, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Draw, 3);
                    HotTrackUpperBound overflowBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in slyOverflow, null, slyOverflowRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(!overflowBound.IsBounded,
                        $"RC109 P1-1: >8 ordered multi-discard permutations MUST strictly return Unbounded (got IsBounded={overflowBound.IsBounded}, dead={overflowBound.IsDead}).");

                    // Non-Sly / single-Sly multi-discard MUST keep Unordered (0 extra branching) + 0 B hot-path allocation!
                    CombatHotState noSlyHand = MakeBaseState(40, 80, enemyHp: 15, energy: 1);
                    HotPiles.AddCard(ref noSlyHand, new HotCard { CardDefId = 4, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                    HotPiles.AddCard(ref noSlyHand, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Hand, 1);
                    HotPiles.AddCard(ref noSlyHand, new HotCard { CardDefId = 4, CardUid = 3, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 2);
                    Check(!HotCombatEngine.HasOrderSensitiveMultiDiscardInHand(in noSlyHand, maxPicks: 2),
                        "RC109 P1-1: hand with <2 Sly cards must remain unordered (zero overhead).");
                    HotPiles.AddCard(ref noSlyHand, new HotCard { CardDefId = 3, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Hand, 3);
                    Check(HotCombatEngine.HasOrderSensitiveMultiDiscardInHand(in noSlyHand, maxPicks: 2)
                        && !HotCombatEngine.HasOrderSensitiveMultiDiscardInHand(in noSlyHand, maxPicks: 1),
                        "RC109 P1-1: hand with >=2 Sly cards must be order-sensitive iff maxPicks >= 2.");

                    _ = HotForcedEndTurnBoundEngine.ComputeUncached(in slyState, null, slyRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    long p1AllocBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int iter = 0; iter < 50; iter++)
                    {
                        _ = HotCombatEngine.HasOrderSensitiveMultiDiscardInHand(in noSlyHand, maxPicks: 2);
                        _ = HotForcedEndTurnBoundEngine.ComputeUncached(in slyState, null, slyRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    }
                    long p1Alloc = GC.GetAllocatedBytesForCurrentThread() - p1AllocBefore;
                    Check(p1Alloc == 0, $"RC109 P1-1: Sly multi-discard forced-EndTurn hot path allocated {p1Alloc} B (expected 0).");

                    // ---- RC109 Astra P1-1b: Stratagem & ForegoneConclusion draw-to-hand multi-pick ordering ----
                    // 4 HP, 3 stacks ToolsOfTheTrade, enemy 5 HP + 5 Thorns, 3 Sly cards in ascending UID order
                    // [1: Flick Flack (4 dmg), 2: Flick Flack+ (5 dmg), 3: Untouchable (6 block)].
                    // All 3 ascending-UID pairs fire Flick Flack/Flick Flack+ before Untouchable -> 5 Thorns kills 4 HP player.
                    // Only the reverse ordered pick (Untouchable -> Flick Flack+) puts Untouchable first in Hand so
                    // ToolsOfTheTrade's handCount<=3 bypass discards Untouchable (+6 block) then Flick Flack+ (5 dmg kills 5 HP enemy,
                    // 5 Thorns absorbed by 6 block -> 4 HP surviving win!).
                    HotPowerDef stratagemPow = MakeSyntheticPowerDef(4, HotPowerId.StratagemPower, HotPowerDomain.Silent, "STRATAGEM_POWER", PowerType.Buff, HotHookMask.AfterShuffle);
                    HotPowerDef foregonePow = MakeSyntheticPowerDef(5, HotPowerId.ForegoneConclusionPower, HotPowerDomain.Regent, "FOREGONE_CONCLUSION_POWER", PowerType.Buff, HotHookMask.BeforeHandDraw);
                    HotRules drawPickRules = BuildRichSyntheticRules(
                        [null!, flickFlack, flickFlackPlus, untouchable, plainCost2],
                        slyOps,
                        [null!, toolsPow, thornsPow, poisonPow, stratagemPow, foregonePow],
                        [null!],
                        enemyDamage: 0,
                        baseMaxEnergy: 1,
                        baseHandDraw: 1);

                    // 1) Stratagem (2-pick on AfterShuffle when Turn-2 draw shuffles 3 Sly cards from Discard -> Draw)
                    CombatHotState stratagemState = MakeBaseState(4, 80, enemyHp: 5, energy: 0);
                    stratagemState.Counters[(int)HotCounterSlot.BaseHandDraw] = 1;
                    stratagemState.PowerCount = 3;
                    stratagemState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 3 }; // ToolsOfTheTrade(3)
                    stratagemState.Powers[1] = new HotPower { OwnerSlot = 0, PowerDefId = 4, Amount = 2 }; // Stratagem(2)
                    stratagemState.Powers[2] = new HotPower { OwnerSlot = 3, PowerDefId = 2, Amount = 5 }; // Enemy Thorns(5)
                    stratagemState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart | HotHookMask.AfterShuffle | HotHookMask.BeforeDamageReceived);
                    HotPiles.AddCard(ref stratagemState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Discard, 0);
                    HotPiles.AddCard(ref stratagemState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Discard, 1);
                    HotPiles.AddCard(ref stratagemState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Discard, 2);

                    Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                            in stratagemState, null, drawPickRules, in slyPol, false, false, false, false),
                        "RC109 P1-1b: Stratagem Turn-1 state must be a forced EndTurn boundary.");
                    HotTrackUpperBound stratagemBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in stratagemState, null, drawPickRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(stratagemBound.IsBounded && !stratagemBound.IsDead && stratagemBound.MinProjectedBattleHpLost == 0,
                        $"RC109 P1-1b: Stratagem 3-pick-2 MUST enumerate all 6 ordered picks and NOT return Dead (got b={stratagemBound.IsBounded}, dead={stratagemBound.IsDead}, hp={stratagemBound.MinProjectedBattleHpLost}).");

                    HotPassOutcome stratagemPass = RunPassCustom(
                        new HotRootBundle(drawPickRules, stratagemState, null), in slyPol, [],
                        allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                        seedIncumbent: worseInc);
                    Check(stratagemPass.HasVictory && stratagemPass.BestKey.Survives && stratagemPass.BestKey.PlayerHp == 4 && stratagemPass.BestKey.ProjectedBattleHpLost == 0,
                        $"RC109 P1-1b: Stratagem search MUST find 4 HP surviving win via Untouchable->FlickFlack+ (got won={stratagemPass.HasVictory}, surv={stratagemPass.BestKey.Survives}, hp={stratagemPass.BestKey.PlayerHp}, lost={stratagemPass.BestKey.ProjectedBattleHpLost}).");

                    CombatHotState stratagemOverflow = stratagemState;
                    HotPiles.AddCard(ref stratagemOverflow, new HotCard { CardDefId = 4, CardUid = 4, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Discard, 3);
                    HotTrackUpperBound stratagemOverflowBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in stratagemOverflow, null, drawPickRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(!stratagemOverflowBound.IsBounded,
                        $"RC109 P1-1b: Stratagem 4-pick-2 (12 > 8 ordered picks) MUST return Unbounded (got IsBounded={stratagemOverflowBound.IsBounded}, dead={stratagemOverflowBound.IsDead}).");

                    // 2) ForegoneConclusion (2-pick on BeforeHandDraw from 3 Sly cards in Draw pile)
                    CombatHotState foregoneState = MakeBaseState(4, 80, enemyHp: 5, energy: 0);
                    foregoneState.Counters[(int)HotCounterSlot.BaseHandDraw] = 1;
                    foregoneState.PowerCount = 3;
                    foregoneState.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 3 }; // ToolsOfTheTrade(3)
                    foregoneState.Powers[1] = new HotPower { OwnerSlot = 0, PowerDefId = 5, Amount = 2 }; // ForegoneConclusion(2)
                    foregoneState.Powers[2] = new HotPower { OwnerSlot = 3, PowerDefId = 2, Amount = 5 }; // Enemy Thorns(5)
                    foregoneState.ActiveHookMask = (ulong)(HotHookMask.ModifyHandDraw | HotHookMask.AfterSideTurnStart | HotHookMask.BeforeHandDraw | HotHookMask.BeforeDamageReceived);
                    HotPiles.AddCard(ref foregoneState, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 0);
                    HotPiles.AddCard(ref foregoneState, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 1);
                    HotPiles.AddCard(ref foregoneState, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Draw, 2);

                    Check(HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                            in foregoneState, null, drawPickRules, in slyPol, false, false, false, false),
                        "RC109 P1-1b: ForegoneConclusion Turn-1 state must be a forced EndTurn boundary.");
                    HotTrackUpperBound foregoneBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in foregoneState, null, drawPickRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(foregoneBound.IsBounded && !foregoneBound.IsDead && foregoneBound.MinProjectedBattleHpLost == 0,
                        $"RC109 P1-1b: ForegoneConclusion 3-pick-2 MUST enumerate all 6 ordered picks and NOT return Dead (got b={foregoneBound.IsBounded}, dead={foregoneBound.IsDead}, hp={foregoneBound.MinProjectedBattleHpLost}).");

                    HotPassOutcome foregonePass = RunPassCustom(
                        new HotRootBundle(drawPickRules, foregoneState, null), in slyPol, [],
                        allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                        seedIncumbent: worseInc);
                    Check(foregonePass.HasVictory && foregonePass.BestKey.Survives && foregonePass.BestKey.PlayerHp == 4 && foregonePass.BestKey.ProjectedBattleHpLost == 0,
                        $"RC109 P1-1b: ForegoneConclusion search MUST find 4 HP surviving win via Untouchable->FlickFlack+ (got won={foregonePass.HasVictory}, surv={foregonePass.BestKey.Survives}, hp={foregonePass.BestKey.PlayerHp}, lost={foregonePass.BestKey.ProjectedBattleHpLost}).");

                    CombatHotState foregoneOverflow = foregoneState;
                    HotPiles.AddCard(ref foregoneOverflow, new HotCard { CardDefId = 4, CardUid = 4, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Draw, 3);
                    HotTrackUpperBound foregoneOverflowBound = HotForcedEndTurnBoundEngine.ComputeUncached(
                        in foregoneOverflow, null, drawPickRules, in slyPol, in zKey,
                        ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    Check(!foregoneOverflowBound.IsBounded,
                        $"RC109 P1-1b: ForegoneConclusion 4-pick-2 (12 > 8 ordered picks) MUST return Unbounded (got IsBounded={foregoneOverflowBound.IsBounded}, dead={foregoneOverflowBound.IsDead}).");

                    // 3) 0 B hot-path allocation check for both Stratagem and ForegoneConclusion ordered 6-pick lookaheads
                    _ = HotForcedEndTurnBoundEngine.ComputeUncached(in stratagemState, null, drawPickRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    _ = HotForcedEndTurnBoundEngine.ComputeUncached(in foregoneState, null, drawPickRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    long p1bAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int iter = 0; iter < 50; iter++)
                    {
                        _ = HotForcedEndTurnBoundEngine.ComputeUncached(in stratagemState, null, drawPickRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                        _ = HotForcedEndTurnBoundEngine.ComputeUncached(in foregoneState, null, drawPickRules, in slyPol, in zKey, ref baseBuf, ref workBuf, fScratch, fOptBuf, fLayerA, fLayerB);
                    }
                    long p1bAlloc = GC.GetAllocatedBytesForCurrentThread() - p1bAllocBefore;
                    Check(p1bAlloc == 0, $"RC109 P1-1b: Stratagem/ForegoneConclusion ordered draw-to-hand lookahead allocated {p1bAlloc} B (expected 0).");
                }

                // ---- RC109 Astra P1-2: CanUseEntropicGeneratedBeyondPaidCap in TryCheckForcedEndTurnIncumbentPrune & L2 & Cache ----
                {
                    HotCardDef plainCost2 = MakeTestCard(1, "PLAIN_COST2", CardType.Skill, TargetType.Self, cost: 2);
                    HotPotionDef entropicDef = MakeTestPotion(1, HotCustomPotionId.EntropicBrew, "ENTROPIC_BREW", PotionRarity.Rare, TargetType.Self, primaryValue: 1, canHeal: false, canGenerateUnknown: true);
                    HotPotionDef fireDef = MakeTestPotion(2, HotCustomPotionId.FirePotion, "FIRE_POTION", PotionRarity.Common, TargetType.AnyEnemy, primaryValue: 20);
                    HotRules entRules = BuildRichSyntheticRules(
                        [null!, plainCost2],
                        [],
                        [null!],
                        [null!, entropicDef, fireDef],
                        enemyDamage: 10,
                        baseMaxEnergy: 1,
                        baseHandDraw: 1,
                        unlockedPotionPool: [2]);

                    HotSearchPolicy entPol = new(
                        6, 80, effectivePotionPolicy: SolverPotionPolicy.Smart,
                        emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                        paidOptionalSlotMask: 0b0001,
                        paidEntropicBrewSlotMask: 0b0001,
                        paidUnknownGenSlotMask: 0b0001,
                        paidSlotMinSpendCenti: [1000],
                        paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                        paidSlotHealParam: [0],
                        potionCarryHp: [0, 10, 9]);

                    // Direct permission + forced boundary check after consuming root EntropicBrew (bit 0) generating FirePotion at slot 0 under MaxOptionalPaidPotions=1
                    CombatHotState postEntropic = MakeBaseState(6, 80, enemyHp: 15, energy: 0, potionSlots: 2);
                    postEntropic.Potions[0] = 2; // combat-generated FirePotion
                    postEntropic.CombatGeneratedPotionMask = 0b0001;
                    HotPiles.AddCard(ref postEntropic, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);

                    HotForcedEndTurnBoundEngine.ResolveContinuationPaidPermissions(
                        in postEntropic, currentPotionMask: 0b0001, currentOptionalPaidCount: 1, in entPol,
                        allowPaidOptionalPotionsInContinuation: true, maxOptionalPaidPotions: 1,
                        out bool allowPaidCont, out bool allowPaidGenCont);
                    Check(!allowPaidCont && allowPaidGenCont,
                        "RC109 P1-2: post-EntropicBrew at MaxOptionalPaidPotions=1 must keep root paid blocked while allowing generated paid potion.");
                    Check(!HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                            in postEntropic, null, entRules, in entPol,
                            allowPaidCont, allowFreeInContinuation: true, allowForcedInContinuation: false,
                            canUseMoreExplicitPotions: true, allowPaidGeneratedInContinuation: allowPaidGenCont),
                        "RC109 P1-2: post-EntropicBrew state with generated FirePotion MUST NOT be treated as a forced EndTurn boundary.");

                    // Root non-generated FirePotion at slot 1 with no generated potions MUST stay blocked at MaxOptionalPaidPotions=1
                    CombatHotState rootOnlyFire = MakeBaseState(6, 80, enemyHp: 15, energy: 0, potionSlots: 2);
                    rootOnlyFire.Potions[1] = 2;
                    rootOnlyFire.CombatGeneratedPotionMask = 0;
                    HotPiles.AddCard(ref rootOnlyFire, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                    HotForcedEndTurnBoundEngine.ResolveContinuationPaidPermissions(
                        in rootOnlyFire, currentPotionMask: 0b0001, currentOptionalPaidCount: 1, in entPol,
                        allowPaidOptionalPotionsInContinuation: true, maxOptionalPaidPotions: 1,
                        out bool allowPaidRootOnly, out bool allowPaidGenRootOnly);
                    Check(!allowPaidRootOnly && !allowPaidGenRootOnly
                        && HotForcedEndTurnBoundEngine.IsForcedTurnBoundary(
                            in rootOnlyFire, null, entRules, in entPol,
                            allowPaidRootOnly, allowFreeInContinuation: true, allowForcedInContinuation: false,
                            canUseMoreExplicitPotions: true, allowPaidGeneratedInContinuation: allowPaidGenRootOnly),
                        "RC109 P1-2: root paid potion without generated potion must stay blocked at MaxOptionalPaidPotions=1.");

                    // Cache key isolation: AllowPaidGeneratedInContinuation must not alias None or AllowPaidInContinuation
                    using (HotForcedEndTurnBoundCache entCache = new())
                    {
                        byte pid = entCache.ResolvePolicyId(entRules, in entPol);
                        byte[] packBuf = new byte[HotLimits.MaxPackedStateBytes];
                        HotColdSidecar? cNull = null;
                        CombatHotState packState = rootOnlyFire;
                        int pLen = HotStatePacker.Pack(ref packState, ref cNull, packBuf, canonicalize: true);
                        HotHash128 pHash = HotHash.ComputeHash(packBuf.AsSpan(0, pLen), null);
                        HotForcedEndTurnConstraintKey kNone = new(pid, 0b0001, 1, 1, 1, 1000, HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions);
                        HotForcedEndTurnConstraintKey kGen = new(pid, 0b0001, 1, 1, 1, 1000, HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions | HotForcedEndTurnTrackFlags.AllowPaidGeneratedInContinuation);
                        HotForcedEndTurnConstraintKey kFull = new(pid, 0b0001, 1, 1, 1, 1000, HotForcedEndTurnTrackFlags.CanUseMoreExplicitPotions | HotForcedEndTurnTrackFlags.AllowPaidInContinuation);
                        HotTrackUpperBound unboundedVal = HotTrackUpperBound.Unbounded;
                        Check(entCache.TryInsert(in pHash, packBuf.AsSpan(0, pLen), null, in kGen, in unboundedVal)
                            && entCache.TryGet(in pHash, packBuf.AsSpan(0, pLen), null, in kGen, out _)
                            && !entCache.TryGet(in pHash, packBuf.AsSpan(0, pLen), null, in kNone, out _)
                            && !entCache.TryGet(in pHash, packBuf.AsSpan(0, pLen), null, in kFull, out _),
                            "RC109 P1-2: AllowPaidGeneratedInContinuation cache key must be strictly isolated from None and AllowPaidInContinuation.");
                    }

                    // L2 RefineL2FrontierNodeBound MUST also respect CanUseEntropicGeneratedBeyondPaidCap!
                    using (PackedStateArena l2Arena = new())
                    using (HotParallelExpander l2Expander = new(1))
                    {
                        byte[] pBuf = new byte[HotLimits.MaxPackedStateBytes];
                        HotColdSidecar? cNull = null;
                        CombatHotState packPost = postEntropic;
                        int pLen = HotStatePacker.Pack(ref packPost, ref cNull, pBuf, canonicalize: true);
                        pBuf.AsSpan(0, pLen).CopyTo(l2Arena.Reserve(pLen));
                        HotStateHandle hPost = l2Arena.CommitReserved(pLen);
                        HotSearchNode postNode = new()
                        {
                            Hash = HotHash.ComputeHash(pBuf.AsSpan(0, pLen), null),
                            StateHandle = hPost,
                            PotionMask = 0b0001,
                            OptionalPaidPotionCount = 1,
                            ExplicitPotionCount = 1,
                            PotionCount = 1,
                            PotionStrategicCost = 10,
                            Turn = 1,
                            PlayerHp = 6,
                        };
                        HotTrackUpperBound staticUnbounded = HotTrackUpperBound.Unbounded;
                        HotWaveStats l2Stats = default;
                        HotTrackUpperBound refined = l2Expander.RefineL2FrontierNodeBound(
                            in postNode, l2Arena, entRules, in entPol, in staticUnbounded,
                            allowPaidInContinuation: true, allowFreeInContinuation: true, allowForcedInContinuation: false,
                            paidTrackRequiresSpend: false, maxPotionUses: -1, nodeNetPotionCostCenti: 1000,
                            ref l2Stats, maxOptionalPaidPotions: 1);
                        Check(!refined.IsDead && !refined.IsBounded,
                            "RC109 P1-2: L2 RefineL2FrontierNodeBound must not tighten post-EntropicBrew node with generated FirePotion to Dead.");
                    }

                    // End-to-end search with MaxOptionalPaidPotions=1 and active certified incumbent (activating TryCheckForcedEndTurnIncumbentPrune!):
                    // Player 6 HP drinks EntropicBrew -> generates FirePotion -> kills 15 HP enemy (avoiding lethal 10 incoming dmg) -> wins at 6 HP!
                    CombatHotState rootEntropic = MakeBaseState(6, 80, enemyHp: 15, energy: 0, potionSlots: 2);
                    rootEntropic.Potions[0] = 1; // EntropicBrew
                    HotPiles.AddCard(ref rootEntropic, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);

                    HotIncumbentBound seedInc = HotIncumbentBound.None;
                    HotRouteKey seedWin = MakeCleanWinKey(-5000, 0, projectedBattleHpLost: 50, endTurn: 5);
                    HotEvaluator.TryUpdateCertifiedIncumbent(ref seedInc, in seedWin, in entPol);

                    HotPassOutcome entPass = RunPassCustom(
                        new HotRootBundle(entRules, rootEntropic, null), in entPol, [10, 0],
                        allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                        seedIncumbent: seedInc, maxOptionalPaidPotions: 1);
                    Check(entPass.HasVictory && entPass.BestKey.Survives && entPass.BestKey.PlayerHp == 6 && entPass.BestKey.ExplicitPotionCount >= 2,
                        $"RC109 P1-2: MaxOptionalPaidPotions=1 + EntropicBrew->FirePotion MUST NOT be pruned by TryCheckForcedEndTurnIncumbentPrune (got won={entPass.HasVictory}, hp={entPass.BestKey.PlayerHp}, expPot={entPass.BestKey.ExplicitPotionCount}, fPrunes={entPass.Stats.ForcedEndTurnPrunes}).");
                }

                // ---- RC109 Astra P1-3: Truncated TurnSetup MUST NOT bypass RequireAtLeastOne & MUST preserve Play-phase continuation ----
                {
                    HotCardEffectOp[] p3Ops =
                    [
                        new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                        new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                    ];
                    HotCardDef[] p3Cards = new HotCardDef[11];
                    for (int i = 1; i <= 6; i++)
                        p3Cards[i] = MakeTestCard((ushort)i, $"SLY_LETHAL_{i}", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: (short)(4 + i), opStart: 0, opCount: 1, baseKeywords: HotCardKeywordMask.Sly);
                    for (int i = 7; i <= 10; i++)
                        p3Cards[i] = MakeTestCard((ushort)i, $"NORM_SKILL_{i - 6}", CardType.Skill, TargetType.Self, cost: 1, block: (short)(i - 5), opStart: 1, opCount: 1);
                    HotPowerDef toolsPow = MakeSyntheticPowerDef(1, HotPowerId.ToolsOfTheTradePower, HotPowerDomain.Silent, "TOOLS_OF_THE_TRADE_POWER", PowerType.Buff, HotHookMask.AfterSideTurnStart);
                    HotPotionDef fireDef = MakeTestPotion(1, HotCustomPotionId.FirePotion, "FIRE_POTION", PotionRarity.Common, TargetType.AnyEnemy, primaryValue: 20);
                    HotRules p3Rules = BuildRichSyntheticRules(
                        p3Cards, p3Ops, [null!, toolsPow], [null!, fireDef],
                        enemyDamage: 0, baseMaxEnergy: 1, baseHandDraw: 5);

                    HotSearchPolicy p3Pol = new(
                        50, 80,
                        effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                        emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                        paidOptionalSlotMask: 0b0001,
                        paidSlotMinSpendCenti: [900],
                        paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone],
                        paidSlotHealParam: [0],
                        potionCarryHp: [0, 9],
                        includeTurnSetup: true);
                    PotionStrategySnapshot reqOneStrategy = new(SolverPotionPolicy.RequireAtLeastOne, []);

                    // 3a: Exact repro — Enemy 1 HP, 4 stacks ToolsOfTheTrade, 9 cards (5 lethal Sly + 4 normal), FirePotion, RequireAtLeastOne, Beam 45 / 15,000 nodes:
                    // MUST retain Play-phase continuation (discarding the 4 normal cards), drink FirePotion, and win satisfying RequireAtLeastOne without bypass!
                    CombatHotState p3Playable = MakeBaseState(50, 80, enemyHp: 1, energy: 1, potionSlots: 1);
                    p3Playable.CombatFlags |= HotCombatFlags.PendingTurnSetup;
                    p3Playable.PlayerPhase = (byte)PlayerTurnPhase.Start;
                    p3Playable.Potions[0] = 1; // FirePotion
                    p3Playable.PowerCount = 1;
                    p3Playable.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 4 };
                    p3Playable.ActiveHookMask = (ulong)HotHookMask.AfterSideTurnStart;
                    for (int i = 0; i < 5; i++)
                        HotPiles.AddCard(ref p3Playable, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(i + 1), BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Hand, i);
                    for (int i = 0; i < 4; i++)
                        HotPiles.AddCard(ref p3Playable, new HotCard { CardDefId = (ushort)(7 + i), CardUid = (ushort)(6 + i), BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 5 + i);

                    HotPassOutcome p3Dop1 = RunPassCustom(
                        new HotRootBundle(p3Rules, p3Playable, null), in p3Pol, [9],
                        allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                        beamWidth: 45, maxNodesForPass: 15_000);
                    Check(p3Dop1.HasVictory && p3Dop1.BestKey.Survives && p3Dop1.BestKey.ExplicitPotionCount == 1
                        && !p3Dop1.HardPotionConstraintBypassedByPrePlayVictory,
                        $"RC109 P1-3a: 9-pick-4 (5 lethal Sly + 4 normal) MUST preserve Play continuation and win using FirePotion (got won={p3Dop1.HasVictory}, expPot={p3Dop1.BestKey.ExplicitPotionCount}, bypass={p3Dop1.HardPotionConstraintBypassedByPrePlayVictory}, trunc={p3Dop1.Stats.BranchTruncations}).");
                    HotRouteKey p3Key1 = p3Dop1.BestKey;
                    HotSearchCoordinator.ValidateHardPotionConstraints(in p3Key1, p3Dop1.HasBest, in p3Pol, reqOneStrategy, allowPrePlayVictoryBypass: p3Dop1.HardPotionConstraintBypassedByPrePlayVictory);

                    // 3b: Truncated TurnSetup with NO discovered Play continuation (6 distinct lethal Sly + 3 distinct normal, pick 4 -> truncated P(9,4)=3024):
                    // MUST NOT grant HardPotionConstraintBypassedByPrePlayVictory and MUST fail ValidateHardPotionConstraints!
                    CombatHotState p3TruncatedAllLethal = MakeBaseState(50, 80, enemyHp: 1, energy: 1, potionSlots: 1);
                    p3TruncatedAllLethal.CombatFlags |= HotCombatFlags.PendingTurnSetup;
                    p3TruncatedAllLethal.PlayerPhase = (byte)PlayerTurnPhase.Start;
                    p3TruncatedAllLethal.Potions[0] = 1;
                    p3TruncatedAllLethal.PowerCount = 1;
                    p3TruncatedAllLethal.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 4 };
                    p3TruncatedAllLethal.ActiveHookMask = (ulong)HotHookMask.AfterSideTurnStart;
                    for (int i = 0; i < 6; i++)
                        HotPiles.AddCard(ref p3TruncatedAllLethal, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(i + 1), BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Hand, i);
                    for (int i = 0; i < 3; i++)
                        HotPiles.AddCard(ref p3TruncatedAllLethal, new HotCard { CardDefId = (ushort)(7 + i), CardUid = (ushort)(7 + i), BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 6 + i);

                    HotPassOutcome p3TruncPass = RunPassCustom(
                        new HotRootBundle(p3Rules, p3TruncatedAllLethal, null), in p3Pol, [9],
                        allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                        beamWidth: 45, maxNodesForPass: 15_000);
                    Check(p3TruncPass.Stats.BranchTruncations > 0 && !p3TruncPass.HardPotionConstraintBypassedByPrePlayVictory,
                        $"RC109 P1-3b: truncated TurnSetup MUST NEVER grant HardPotionConstraintBypassedByPrePlayVictory (trunc={p3TruncPass.Stats.BranchTruncations}, bypass={p3TruncPass.HardPotionConstraintBypassedByPrePlayVictory}).");
                    bool threwOnTruncBypass = false;
                    try
                    {
                        HotRouteKey tk = p3TruncPass.BestKey;
                        HotSearchCoordinator.ValidateHardPotionConstraints(in tk, p3TruncPass.HasBest, in p3Pol, reqOneStrategy, allowPrePlayVictoryBypass: p3TruncPass.HardPotionConstraintBypassedByPrePlayVictory);
                    }
                    catch (PotionPolicyUnsatisfiedException)
                    {
                        threwOnTruncBypass = true;
                    }
                    Check(threwOnTruncBypass,
                        "RC109 P1-3b: ValidateHardPotionConstraints MUST reject truncated TurnSetup 0-potion victory.");

                    // 3c: True exhaustive (0-truncation) pre-Play victory (3 lethal Sly cards, pick 1) MUST STILL grant bypass & CertifiedCompletion!
                    CombatHotState p3ExhaustiveLethal = MakeBaseState(50, 80, enemyHp: 1, energy: 1, potionSlots: 1);
                    p3ExhaustiveLethal.CombatFlags |= HotCombatFlags.PendingTurnSetup;
                    p3ExhaustiveLethal.PlayerPhase = (byte)PlayerTurnPhase.Start;
                    p3ExhaustiveLethal.Potions[0] = 1;
                    p3ExhaustiveLethal.PowerCount = 1;
                    p3ExhaustiveLethal.Powers[0] = new HotPower { OwnerSlot = 0, PowerDefId = 1, Amount = 1 };
                    p3ExhaustiveLethal.ActiveHookMask = (ulong)HotHookMask.AfterSideTurnStart;
                    for (int i = 0; i < 3; i++)
                        HotPiles.AddCard(ref p3ExhaustiveLethal, new HotCard { CardDefId = (ushort)(i + 1), CardUid = (ushort)(i + 1), BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Sly }, HotPileKind.Hand, i);

                    HotPassOutcome p3ExhaustPass = RunPassCustom(
                        new HotRootBundle(p3Rules, p3ExhaustiveLethal, null), in p3Pol, [9],
                        allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                        beamWidth: 45, maxNodesForPass: 15_000);
                    Check(p3ExhaustPass.Stats.BranchTruncations == 0
                        && p3ExhaustPass.HardPotionConstraintBypassedByPrePlayVictory
                        && p3ExhaustPass.HasVictory && p3ExhaustPass.BestKey.Won && p3ExhaustPass.BestKey.Survives
                        && p3ExhaustPass.WasLosslesslyExhausted,
                        $"RC109 P1-3c: exhaustive 0-truncation TurnSetup auto-victory MUST keep bypass & CertifiedCompletion (trunc={p3ExhaustPass.Stats.BranchTruncations}, bypass={p3ExhaustPass.HardPotionConstraintBypassedByPrePlayVictory}, won={p3ExhaustPass.HasVictory}, cert={p3ExhaustPass.WasLosslesslyExhausted}).");
                }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite7Opt1(
                out HotRootBundle quasarOracleBundle,
                out HotSearchPolicy quasarOraclePol,
                out HotRootBundle eidolonOracleBundle,
                out HotSearchPolicy eidolonOraclePol)
            {
            // ---- Wave B Opt #1: Per-subtree reachable healing, generation & growth analysis ----
            {
                // Opt1-1a: Filtered generation pool transitive closure (clean pool vs hazardous 2nd-order pool)
                HotCardEffectOp[] closureOps =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.Heal, HotCardOpFlags.UseCardMagic),
                ];
                HotCardDef cleanHit = MakeTestCard(1, "CLEAN_HIT", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotCardDef quasarCard = MakeTestCard(2, "QUASAR", CardType.Skill, TargetType.Self, cost: 0, cardId: HotCustomCardId.Quasar, canGenerateUnknown: true, baseKeywords: HotCardKeywordMask.Exhaust, baseStarCost: 0);
                HotCardDef discoveryCard = MakeTestCard(3, "DISCOVERY", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.Discovery, canGenerateUnknown: true, baseKeywords: HotCardKeywordMask.Exhaust);
                HotCardDef deckOnlyGa = MakeTestCard(4, "GENETIC_ALGORITHM", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.GeneticAlgorithm);
                HotCardDef bandageUp = MakeTestCard(5, "BANDAGE_UP", CardType.Skill, TargetType.Self, cost: 0, magic: 4, opStart: 1, opCount: 1, canHeal: true, baseKeywords: HotCardKeywordMask.Exhaust);

                // Clean 2-hop closure: QUASAR -> CombatColorlessPool [CLEAN_HIT, DISCOVERY] -> UnlockedChar [CLEAN_HIT, GENETIC_ALGORITHM (DeckOnlyGrowth)]
                // Generated GeneticAlgorithm has HasDeckVersion == false so cannot grow -> entire closure is 0-hazard!
                HotRules cleanClosureRules = BuildRichSyntheticRules(
                    [null!, cleanHit, quasarCard, discoveryCard, deckOnlyGa],
                    closureOps, [null!], [null!], enemyDamage: 6,
                    combatColorlessPool: [1, 3],
                    unlockedCharPool: [1, 4]);
                CombatHotState cleanQuasarState = MakeBaseState(70, 90, enemyHp: 12, energy: 2);
                HotPiles.AddCard(ref cleanQuasarState, new HotCard { CardDefId = 2, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 0, BaseStarCost = 0, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                HotSubtreeHazardFlags cleanClosureHazards = HotSubtreeReachability.ScanStateHazards(
                    in cleanQuasarState, null, cleanClosureRules, hasSozu: false, ignoreLongTermRewards: false);
                Check(cleanClosureHazards == HotSubtreeHazardFlags.Scanned,
                    $"Suite 7 (Opt1-1a): clean 2-hop QUASAR->Discovery->DeckOnlyGA closure MUST be 0-hazard Scanned, got {cleanClosureHazards}.");

                // Hazardous 2-hop closure: QUASAR -> CombatColorlessPool [DISCOVERY] -> UnlockedChar [BANDAGE_UP] -> MUST flag NonPotionHealOrMaxHp!
                HotRules twoHopHazardRules = BuildRichSyntheticRules(
                    [null!, cleanHit, quasarCard, discoveryCard, bandageUp],
                    closureOps, [null!], [null!], enemyDamage: 6,
                    combatColorlessPool: [3],
                    unlockedCharPool: [4]);
                HotSubtreeHazardFlags twoHopHazards = HotSubtreeReachability.ScanStateHazards(
                    in cleanQuasarState, null, twoHopHazardRules, hasSozu: false, ignoreLongTermRewards: false);
                Check((twoHopHazards & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0,
                    $"Suite 7 (Opt1-1a): 2-hop QUASAR->Discovery->BandageUp closure MUST flag NonPotionHealOrMaxHp, got {twoHopHazards}.");

                // Opt1-1b: QUASAR+1 (Exhaust) with hazardous CombatColorlessPool [CLEAN_HIT, BANDAGE_UP]:
                // Before QUASAR resolves -> Unbounded (cannot prune); after QUASAR resolves harmless CLEAN_HIT -> L2/L3 re-enables and certifies!
                HotCardDef quasarStrike5 = MakeTestCard(1, "Q_STRIKE5", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 0, opCount: 1);
                HotCardDef quasarHit6 = MakeTestCard(2, "Q_HIT6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotCardDef quasarBandage = MakeTestCard(3, "BANDAGE_UP", CardType.Skill, TargetType.Self, cost: 0, magic: 6, opStart: 1, opCount: 1, canHeal: true, baseKeywords: HotCardKeywordMask.Exhaust);
                HotCardDef quasarExh = MakeTestCard(4, "QUASAR", CardType.Skill, TargetType.Self, cost: 0, cardId: HotCustomCardId.Quasar, canGenerateUnknown: true, baseKeywords: HotCardKeywordMask.Exhaust, baseStarCost: 0);
                HotCardDef quasarPing10 = MakeTestCard(5, "Q_PING10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1);
                HotRules qRules = BuildRichSyntheticRules(
                    [null!, quasarStrike5, quasarHit6, quasarBandage, quasarExh, quasarPing10],
                    closureOps, [null!], [null!], enemyDamage: 8, baseMaxEnergy: 2, baseHandDraw: 2,
                    hasAnyHealOrUnknown: true,
                    combatColorlessPool: [2, 3]);
                CombatHotState qState = MakeBaseState(70, 90, enemyHp: 15, energy: 2);
                qState.Rng[(int)HotRngStream.CombatCardGeneration] = new HotRngState { S0 = 11, S1 = 22, S2 = 33, S3 = 44 };
                HotPiles.AddCard(ref qState, new HotCard { CardDefId = 4, CardUid = 1, UpgradeLevel = 1, BaseEnergyCost = 0, BaseStarCost = 0, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref qState, new HotCard { CardDefId = 5, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref qState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2);
                HotPiles.AddCard(ref qState, new HotCard { CardDefId = 1, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref qState, new HotCard { CardDefId = 1, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotSearchPolicy qPol = new(
                    70, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    hasNonDeathSaveHealOrUnknown: true,
                    hasNonPotionNonDeathSaveHealOrUnknown: true,
                    canSubtreeBecomeBounded: true);
                quasarOracleBundle = new HotRootBundle(qRules, qState, null);
                quasarOraclePol = qPol;

                // Direct pre-resolution vs post-resolution subtree scan check
                HotFastSummary qPreSum = HotEvaluator.ExtractStage1(in qState, in qPol, null, qRules);
                Check((qPreSum.SubtreeHazardFlags & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0
                    && !HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        70, 90, 0, 0, 0, 0, 0, allowPaidOptionalPotions: false, in qPol, out _, out _,
                        subtreeHazards: qPreSum.SubtreeHazardFlags),
                    $"Suite 7 (Opt1-1b): unresolved hazardous-pool QUASAR+1 MUST stay Unbounded (flags={qPreSum.SubtreeHazardFlags}).");

                // Simulate QUASAR+1 moved to Exhaust and harmless Q_HIT6 added to Hand -> subtree MUST flip safe and prune!
                CombatHotState qResolvedHarmless = qState;
                HotPiles.MoveCard(ref qResolvedHarmless, 0, HotPileKind.Exhaust, 0);
                HotPiles.AddCard(ref qResolvedHarmless, new HotCard { CardDefId = 2, CardUid = 60, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                qResolvedHarmless.Player.CurrentHp = 62;
                qResolvedHarmless.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] = 8;
                HotFastSummary qHarmlessSum = HotEvaluator.ExtractStage1(in qResolvedHarmless, in qPol, null, qRules);
                HotIncumbentBound qInc = HotIncumbentBound.None;
                HotRouteKey qWin0 = MakeCleanWinKey(0, 0, projectedBattleHpLost: 0, endTurn: 1);
                Check(qHarmlessSum.SubtreeHazardFlags == HotSubtreeHazardFlags.Scanned
                    && HotEvaluator.TryUpdateCertifiedIncumbent(ref qInc, in qWin0, in qPol)
                    && HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        qHarmlessSum.PlayerHp, qHarmlessSum.PlayerMaxHp, 0, 0, 0, 0, 0, false, in qPol,
                        out long qUval, out int qUhp, subtreeHazards: qHarmlessSum.SubtreeHazardFlags)
                    && qUval == -800 && qUhp == -800
                    && HotEvaluator.IsPrunedByCertifiedIncumbent(in qHarmlessSum, 0, 0, 0, in qInc, in qPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-1b): post-QUASAR harmless subtree MUST re-enable L2/L3 with bound (-800,-800) and prune (flags={qHarmlessSum.SubtreeHazardFlags}).");

                // End-to-end RunBeamPass on QUASAR+1 with clean pool (only harmless Q_HIT6 in pool) -> MUST re-enable L2/L3 & certify!
                HotRules qHarmlessOnlyRules = BuildRichSyntheticRules(
                    [null!, quasarStrike5, quasarHit6, quasarBandage, quasarExh, quasarPing10],
                    closureOps, [null!], [null!], enemyDamage: 8, baseMaxEnergy: 2, baseHandDraw: 2,
                    hasAnyHealOrUnknown: true,
                    combatColorlessPool: [2]);
                HotPassOutcome qRun = RunPassCustom(
                    new HotRootBundle(qHarmlessOnlyRules, qState, null), in qPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1);
                Check(qRun.HasVictory && qRun.BestKey.ProjectedBattleHpLost == 0
                    && qRun.StopReason == SearchStopReason.CertifiedCompletion
                    && qRun.Stats.IncumbentPrunes > 0,
                    $"Suite 7 (Opt1-1b): QUASAR+1 harmless-resolution pass MUST certify 0-dmg win with L2/L3 active (won={qRun.HasVictory}, hpLost={qRun.BestKey.ProjectedBattleHpLost}, stop={qRun.StopReason}, prunes={qRun.Stats.IncumbentPrunes}).");

                // Opt1-2: BandageUp exhausted -> subtree re-enables L2/L3 and certifies!
                HotCardDef bdHit5 = MakeTestCard(1, "BD_HIT5", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 0, opCount: 1);
                HotCardDef bdHeal = MakeTestCard(2, "BANDAGE_UP", CardType.Skill, TargetType.Self, cost: 0, magic: 4, opStart: 1, opCount: 1, canHeal: true, baseKeywords: HotCardKeywordMask.Exhaust);
                HotRules bdRules = BuildRichSyntheticRules(
                    [null!, bdHit5, bdHeal], closureOps, [null!], [null!], enemyDamage: 10, baseMaxEnergy: 1, baseHandDraw: 1,
                    hasAnyHealOrUnknown: true);
                CombatHotState bdState = MakeBaseState(70, 90, enemyHp: 10, energy: 1);
                HotPiles.AddCard(ref bdState, new HotCard { CardDefId = 2, CardUid = 1, BaseEnergyCost = 0, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref bdState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref bdState, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref bdState, new HotCard { CardDefId = 1, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotSearchPolicy bdPol = new(
                    70, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    hasNonDeathSaveHealOrUnknown: true,
                    hasNonPotionNonDeathSaveHealOrUnknown: true,
                    canSubtreeBecomeBounded: true);

                HotFastSummary bdPre = HotEvaluator.ExtractStage1(in bdState, in bdPol, null, bdRules);
                Check((bdPre.SubtreeHazardFlags & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0,
                    $"Suite 7 (Opt1-2): live BANDAGE_UP in Hand MUST set NonPotionHealOrMaxHp (flags={bdPre.SubtreeHazardFlags}).");

                CombatHotState bdPostExhaust = bdState;
                HotPiles.MoveCard(ref bdPostExhaust, 0, HotPileKind.Exhaust, 0);
                bdPostExhaust.Player.CurrentHp = 60;
                bdPostExhaust.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] = 10;
                HotFastSummary bdPost = HotEvaluator.ExtractStage1(in bdPostExhaust, in bdPol, null, bdRules);
                HotIncumbentBound bdInc = HotIncumbentBound.None;
                HotRouteKey bdWinMinus6 = MakeCleanWinKey(-600, 0, projectedBattleHpLost: 10, endTurn: 2);
                Check(bdPost.SubtreeHazardFlags == HotSubtreeHazardFlags.Scanned
                    && HotEvaluator.TryUpdateCertifiedIncumbent(ref bdInc, in bdWinMinus6, in bdPol)
                    && HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        bdPost.PlayerHp, bdPost.PlayerMaxHp, 0, 0, 0, 0, 0, false, in bdPol,
                        out long bdUval, out int bdUhp, subtreeHazards: bdPost.SubtreeHazardFlags)
                    && bdUval == -1000 && bdUhp == -1000
                    && HotEvaluator.IsPrunedByCertifiedIncumbent(in bdPost, 0, 0, 0, in bdInc, in bdPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-2): exhausted BANDAGE_UP MUST re-enable L2/L3 (-1000 < -600) and prune (flags={bdPost.SubtreeHazardFlags}).");

                HotPassOutcome bdRun = RunPassCustom(
                    new HotRootBundle(bdRules, bdState, null), in bdPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1);
                Check(bdRun.HasVictory
                    && bdRun.BestKey.NetPersistentHpDeltaCenti == -600
                    && bdRun.StopReason == SearchStopReason.CertifiedCompletion,
                    $"Suite 7 (Opt1-2): BANDAGE_UP fight MUST find optimal -600 heal win and certify after exhaust (won={bdRun.HasVictory}, H={bdRun.BestKey.NetPersistentHpDeltaCenti}, stop={bdRun.StopReason}).");

                // Opt1-3: Exhaust-returner counterexample protection (Exhume + Exhaust BandageUp, Eidolon + Ethereal BandageUp,
                // NightmarePower + Exhaust BandageUp, plus live RegenPower & CombatGeneratedPotionMask guards!)
                HotCardDef exhumeDef = MakeTestCard(3, "EXHUME", CardType.Skill, TargetType.Self, cost: 1, baseKeywords: HotCardKeywordMask.Exhaust, canReturnFromExhaust: true);
                HotCardDef eidolonDef = MakeTestCard(4, "EIDOLON", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.Eidolon, baseKeywords: HotCardKeywordMask.Exhaust);
                HotCardDef ethBandage = MakeTestCard(5, "BANDAGE_ETH", CardType.Skill, TargetType.Self, cost: 0, magic: 6, opStart: 1, opCount: 1, canHeal: true, baseKeywords: HotCardKeywordMask.Ethereal | HotCardKeywordMask.Exhaust);
                HotPowerDef nmPowDef = MakeSyntheticPowerDef(1, HotPowerId.NightmarePower, HotPowerDomain.Core, "NIGHTMARE_POWER", PowerType.Buff, HotHookMask.BeforeHandDraw);
                HotPowerDef rgPowDef = MakeSyntheticPowerDef(2, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotRules exhumeRules = BuildRichSyntheticRules(
                    [null!, bdHit5, bdHeal, exhumeDef, eidolonDef, ethBandage],
                    closureOps, [null!, nmPowDef, rgPowDef], [null!], enemyDamage: 6, baseMaxEnergy: 2, baseHandDraw: 2,
                    hasAnyHealOrUnknown: true);

                // 3a: Live EXHUME in Hand + BANDAGE_UP in Exhaust -> MUST NOT enable L2/L3!
                CombatHotState exhumeState = MakeBaseState(60, 90, enemyHp: 10, energy: 2);
                exhumeState.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] = 10;
                HotPiles.AddCard(ref exhumeState, new HotCard { CardDefId = 3, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref exhumeState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref exhumeState, new HotCard { CardDefId = 2, CardUid = 3, BaseEnergyCost = 0, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Exhaust, 0);
                HotFastSummary exhumeLiveSum = HotEvaluator.ExtractStage1(in exhumeState, in bdPol, null, exhumeRules);
                Check((exhumeLiveSum.SubtreeHazardFlags & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0
                    && !HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        60, 90, 0, 0, 0, 0, 0, false, in bdPol, out _, out _, subtreeHazards: exhumeLiveSum.SubtreeHazardFlags)
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in exhumeLiveSum, 0, 0, 0, in bdInc, in bdPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-3a): live EXHUME + Exhaust BANDAGE_UP MUST stay Unbounded and NEVER prune (flags={exhumeLiveSum.SubtreeHazardFlags}).");

                // Once EXHUME itself is exhausted (no returner remains), subtree flips safe!
                CombatHotState exhumeGoneState = exhumeState;
                HotPiles.MoveCard(ref exhumeGoneState, 0, HotPileKind.Exhaust, 1);
                HotFastSummary exhumeGoneSum = HotEvaluator.ExtractStage1(in exhumeGoneState, in bdPol, null, exhumeRules);
                Check(exhumeGoneSum.SubtreeHazardFlags == HotSubtreeHazardFlags.Scanned
                    && HotEvaluator.IsPrunedByCertifiedIncumbent(in exhumeGoneSum, 0, 0, 0, in bdInc, in bdPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-3a): once EXHUME itself is exhausted, subtree MUST re-enable L2/L3 and prune (flags={exhumeGoneSum.SubtreeHazardFlags}).");

                // 3b: NightmarePower referencing Exhaust BANDAGE_UP by AuxCardUid -> MUST stay Unbounded!
                CombatHotState nmState = exhumeGoneState;
                nmState.Powers[0] = new HotPower { PowerDefId = 1, OwnerSlot = 0, Amount = 3, AuxCardUid = 3 };
                nmState.PowerCount = 1;
                HotFastSummary nmSum = HotEvaluator.ExtractStage1(in nmState, in bdPol, null, exhumeRules);
                Check((nmSum.SubtreeHazardFlags & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in nmSum, 0, 0, 0, in bdInc, in bdPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-3b): active NightmarePower targeting Exhaust BANDAGE_UP MUST stay Unbounded (flags={nmSum.SubtreeHazardFlags}).");

                // 3c: Live RegenPower & live CombatGeneratedPotionMask -> MUST stay Unbounded (adfddfbf P0-2 & P0-3 guards)!
                CombatHotState liveRegenState = exhumeGoneState;
                liveRegenState.Powers[0] = new HotPower { PowerDefId = 2, OwnerSlot = 0, Amount = 5 };
                liveRegenState.PowerCount = 1;
                HotFastSummary liveRegenSum = HotEvaluator.ExtractStage1(in liveRegenState, in bdPol, null, exhumeRules);
                Check((liveRegenSum.SubtreeHazardFlags & HotSubtreeHazardFlags.ActiveRegenPower) != 0
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in liveRegenSum, 0, 0, 0, in bdInc, in bdPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-3c): live RegenPower MUST stay Unbounded (flags={liveRegenSum.SubtreeHazardFlags}).");

                HotSearchPolicy liveGenPotPol = new(
                    70, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    hasNonDeathSaveHealOrUnknown: true,
                    hasNonPotionNonDeathSaveHealOrUnknown: true,
                    potionCarryHp: [0, 9],
                    canSubtreeBecomeBounded: true);
                CombatHotState liveGenPotState = exhumeGoneState;
                liveGenPotState.PotionSlotCount = 1;
                liveGenPotState.Potions[0] = 1;
                liveGenPotState.CombatGeneratedPotionMask = 0b0001;
                HotFastSummary liveGenPotSum = HotEvaluator.ExtractStage1(in liveGenPotState, in liveGenPotPol, null, exhumeRules);
                Check((liveGenPotSum.SubtreeHazardFlags & HotSubtreeHazardFlags.LiveCombatGeneratedPotion) != 0
                    && !HotEvaluator.IsPrunedByCertifiedIncumbent(in liveGenPotSum, 0, 0, 0, in bdInc, in liveGenPotPol, 0, allowPaidOptionalPotions: false),
                    $"Suite 7 (Opt1-3c): live CombatGeneratedPotionMask MUST stay Unbounded (flags={liveGenPotSum.SubtreeHazardFlags}).");

                // Build Eidolon + Ethereal BandageUp fight for Suite 8j Oracle parity (Turn 1 play Ethereal Bandage -> Exhaust; Turn 2 Eidolon replays it from Exhaust!)
                CombatHotState eidState = MakeBaseState(70, 90, enemyHp: 10, energy: 2);
                HotPiles.AddCard(ref eidState, new HotCard { CardDefId = 5, CardUid = 1, BaseEnergyCost = 0, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Ethereal | HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref eidState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref eidState, new HotCard { CardDefId = 4, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref eidState, new HotCard { CardDefId = 1, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                eidolonOracleBundle = new HotRootBundle(exhumeRules, eidState, null);
                eidolonOraclePol = new HotSearchPolicy(
                    70, 90, effectivePotionPolicy: SolverPotionPolicy.Disabled,
                    hasNonDeathSaveHealOrUnknown: true,
                    hasNonPotionNonDeathSaveHealOrUnknown: true,
                    canSubtreeBecomeBounded: true);

                // Opt1-4: 0 B hot-path managed allocation verification across 1,000 ScanStateHazards + ExtractStage1 + Bound calls!
                _ = exhumeRules.SubtreeCapabilities; // ensure root table warmed once off hot path
                _ = HotSubtreeReachability.ScanStateHazards(in exhumeState, null, exhumeRules, hasSozu: false, ignoreLongTermRewards: false);
                _ = HotEvaluator.ExtractStage1(in exhumeGoneState, in bdPol, null, exhumeRules);
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                int accMask = 0;
                for (int i = 0; i < 1000; i++)
                {
                    HotSubtreeHazardFlags f1 = HotSubtreeReachability.ScanStateHazards(in exhumeState, null, exhumeRules, hasSozu: false, ignoreLongTermRewards: false);
                    HotFastSummary fs = HotEvaluator.ExtractStage1(in exhumeGoneState, in bdPol, null, exhumeRules);
                    bool bounded = HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                        fs.PlayerHp, fs.PlayerMaxHp, 0, 0, 0, 0, 0, false, in bdPol, out long uv, out _, subtreeHazards: fs.SubtreeHazardFlags);
                    accMask ^= (int)f1 ^ (int)fs.SubtreeHazardFlags ^ (bounded ? (int)uv : 0);
                }
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                Check(allocAfter - allocBefore == 0 && accMask != int.MinValue,
                    $"Suite 7 (Opt1-4): per-subtree scan + ExtractStage1 + bound MUST allocate 0 B on hot path, got {allocAfter - allocBefore} B.");

                // Opt1-5: POWER_POTION / WHITE_NOISE with SELF_REPAIR (direct CanHealPlayer AND bytecode ApplyPowerSelf -> heal power)
                // plus full generator-potion soundness audit (SKILL_POTION, ATTACK_POTION, COLORLESS_POTION, OROBIC_ACID, ENTROPIC_BREW).
                {
                    HotPowerDef selfRepairPow = new()
                    {
                        DefId = 1,
                        PowerId = HotPowerId.None,
                        Domain = HotPowerDomain.Defect,
                        Entry = "SELF_REPAIR_POWER",
                        Type = PowerType.Buff,
                        StackType = PowerStackType.Counter,
                        HookMask = HotHookMask.AfterCombatEnd,
                        CanHealPlayer = true,
                        HasRelevantTurnStartAmount = false,
                        HasRelevantSkipDurationTick = false,
                        SetupWeight = 0,
                        OrderedVarNames = [],
                        DefaultVarValues = [],
                    };
                    HotCardEffectOp[] potOps =
                    [
                        new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                        new HotCardEffectOp(HotCardOpKind.ApplyPowerSelf, HotCardOpFlags.UseCardMagic, 1),
                    ];
                    HotCardDef cleanAtk = MakeTestCard(1, "CLEAN_ATK", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                    HotCardDef cleanSkl = MakeTestCard(2, "CLEAN_SKL", CardType.Skill, TargetType.Self, cost: 1, block: 5);
                    HotCardDef cleanPow = MakeTestCard(3, "CLEAN_POW", CardType.Power, TargetType.Self, cost: 1);
                    HotCardDef selfRepairDirect = MakeTestCard(4, "SELF_REPAIR", CardType.Power, TargetType.Self, cost: 1, magic: 7, canHeal: true);
                    HotCardDef selfRepairBytecode = MakeTestCard(5, "SELF_REPAIR_BC", CardType.Power, TargetType.Self, cost: 1, magic: 7, opStart: 1, opCount: 1, canHeal: false);
                    HotCardDef whiteNoiseCard = MakeTestCard(6, "WHITE_NOISE", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.WhiteNoise, canGenerateUnknown: true, baseKeywords: HotCardKeywordMask.Exhaust);
                    HotCardDef feedAtk = MakeTestCard(7, "FEED", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, cardId: HotCustomCardId.Feed, canHeal: true);
                    HotCardDef alchSkl = MakeTestCard(8, "ALCHEMIZE", CardType.Skill, TargetType.Self, cost: 1, cardId: HotCustomCardId.Alchemize, canGenerateUnknown: true);
                    HotCardDef healColorless = MakeTestCard(9, "BANDAGE_UP", CardType.Skill, TargetType.Self, cost: 0, canHeal: true);

                    HotPotionDef powerPot = MakeTestPotion(1, HotCustomPotionId.PowerPotion, "POWER_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 1, canGenerateUnknown: true);
                    HotPotionDef skillPot = MakeTestPotion(2, HotCustomPotionId.SkillPotion, "SKILL_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 1, canGenerateUnknown: true);
                    HotPotionDef attackPot = MakeTestPotion(3, HotCustomPotionId.AttackPotion, "ATTACK_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 1, canGenerateUnknown: true);
                    HotPotionDef colorlessPot = MakeTestPotion(4, HotCustomPotionId.ColorlessPotion, "COLORLESS_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 1, canGenerateUnknown: true);
                    HotPotionDef orobicPot = MakeTestPotion(5, HotCustomPotionId.OrobicAcid, "OROBIC_ACID", PotionRarity.Rare, TargetType.Self, primaryValue: 1, canGenerateUnknown: true);
                    HotPotionDef entropicPot = MakeTestPotion(6, HotCustomPotionId.EntropicBrew, "ENTROPIC_BREW", PotionRarity.Rare, TargetType.Self, primaryValue: 1, canHeal: true, canGenerateUnknown: true);

                    HotCardDef[] allCards = [null!, cleanAtk, cleanSkl, cleanPow, selfRepairDirect, selfRepairBytecode, whiteNoiseCard, feedAtk, alchSkl, healColorless];
                    HotPotionDef[] allPots = [null!, powerPot, skillPot, attackPot, colorlessPot, orobicPot, entropicPot];

                    // Case A: SELF_REPAIR (direct CanHealPlayer) in Power pool; clean Attack/Skill/Colorless pools.
                    HotRules srDirectRules = BuildRichSyntheticRules(
                        allCards, potOps, [null!, selfRepairPow], allPots, enemyDamage: 6,
                        combatColorlessPool: [2],
                        combatCharAttackPool: [1],
                        combatCharSkillPool: [2],
                        combatCharPowerPool: [3, 4]);
                    HotSubtreeCapabilityTable tDirect = srDirectRules.SubtreeCapabilities;
                    Check(!tDirect.IsPotionCardGenClean(1, ignoreLongTermRewards: false, hasSozu: false)
                        && !tDirect.IsPotionCardGenClean(5, ignoreLongTermRewards: false, hasSozu: false)
                        && !tDirect.IsPotionCardGenClean(6, ignoreLongTermRewards: false, hasSozu: false)
                        && tDirect.IsPotionCardGenClean(2, ignoreLongTermRewards: false, hasSozu: false)
                        && tDirect.IsPotionCardGenClean(3, ignoreLongTermRewards: false, hasSozu: false)
                        && tDirect.IsPotionCardGenClean(4, ignoreLongTermRewards: false, hasSozu: false),
                        "Suite 7 (Opt1-5a): POWER_POTION/OROBIC_ACID with SELF_REPAIR in Power pool and ENTROPIC_BREW MUST be flagged unclean while clean Skill/Attack/Colorless pools pass.");

                    // Case B: SELF_REPAIR_BC (CanHealPlayer=false on card, heals via ApplyPowerSelf -> SELF_REPAIR_POWER with CanHealPlayer=true)
                    HotRules srBytecodeRules = BuildRichSyntheticRules(
                        allCards, potOps, [null!, selfRepairPow], allPots, enemyDamage: 6,
                        combatColorlessPool: [9],
                        combatCharAttackPool: [7],
                        combatCharSkillPool: [8],
                        combatCharPowerPool: [3, 5]);
                    HotSubtreeCapabilityTable tBc = srBytecodeRules.SubtreeCapabilities;
                    Check(!tBc.IsPotionCardGenClean(1, ignoreLongTermRewards: true, hasSozu: true)
                        && !tBc.IsPotionCardGenClean(2, ignoreLongTermRewards: false, hasSozu: false)
                        && !tBc.IsPotionCardGenClean(3, ignoreLongTermRewards: true, hasSozu: true)
                        && !tBc.IsPotionCardGenClean(4, ignoreLongTermRewards: true, hasSozu: true)
                        && !tBc.IsPotionCardGenClean(5, ignoreLongTermRewards: true, hasSozu: true)
                        && !tBc.IsPotionCardGenClean(6, ignoreLongTermRewards: true, hasSozu: true),
                        "Suite 7 (Opt1-5b): ALL hazardous generator potions (POWER/SKILL/ATTACK/COLORLESS/OROBIC/ENTROPIC) including bytecode-power SELF_REPAIR MUST be flagged unclean.");

                    // Verify WHITE_NOISE with SELF_REPAIR_BC in Power pool blocks ZeroPaid & Paid bounds while live,
                    // and after WHITE_NOISE exhausts (generating clean power), ZeroPaid unblocks while Paid with POWER_POTION stays Unbounded!
                    CombatHotState wnState = MakeBaseState(68, 85, enemyHp: 20, energy: 3, potionSlots: 1);
                    wnState.Potions[0] = 1; // POWER_POTION in belt
                    HotPiles.AddCard(ref wnState, new HotCard { CardDefId = 6, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1, LocalKeywordsMask = HotCardKeywordMask.Exhaust }, HotPileKind.Hand, 0);
                    HotPiles.AddCard(ref wnState, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);

                    HotSubtreeHazardFlags wnLiveFlags = HotSubtreeReachability.ScanStateHazards(
                        in wnState, null, srBytecodeRules, hasSozu: false, ignoreLongTermRewards: false);
                    Check((wnLiveFlags & HotSubtreeHazardFlags.NonPotionHealOrMaxHp) != 0,
                        $"Suite 7 (Opt1-5c): live WHITE_NOISE with SELF_REPAIR_BC in Power pool MUST flag NonPotionHealOrMaxHp, got {wnLiveFlags}.");

                    HotSearchPolicy wnPaidPol = new(
                        68, 85, effectivePotionPolicy: SolverPotionPolicy.Smart,
                        emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                        paidOptionalSlotMask: 0b0001,
                        paidUnknownGenSlotMask: 0b0001, // POWER_POTION flagged unclean -> PaidUnknownGenSlotMask set
                        paidSlotMinSpendCenti: [900],
                        paidSlotHealKind: [0],
                        paidSlotHealParam: [0],
                        hasNonDeathSaveHealOrUnknown: true,
                        hasNonPotionNonDeathSaveHealOrUnknown: true,
                        canSubtreeBecomeBounded: true);

                    Check(!HotEconomicUpperBounds.ComputeStaticPaidCeiling(in wnPaidPol).IsBounded,
                        "Suite 7 (Opt1-5d): Paid ceiling with hazardous POWER_POTION (SELF_REPAIR in pool) MUST be Unbounded.");

                    CombatHotState wnExhausted = wnState;
                    HotPiles.MoveCard(ref wnExhausted, 0, HotPileKind.Exhaust, 0);
                    HotPiles.AddCard(ref wnExhausted, new HotCard { CardDefId = 3, CardUid = 99, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                    HotFastSummary wnExhSum = HotEvaluator.ExtractStage1(in wnExhausted, in wnPaidPol, null, srBytecodeRules);
                    Check(wnExhSum.SubtreeHazardFlags == HotSubtreeHazardFlags.Scanned
                        && HotEconomicUpperBounds.TryComputeNodeTerminalUpperBound(
                            68, 85, 0, 0, 0, 0, 0, allowPaidOptionalPotions: false, in wnPaidPol, out _, out _, subtreeHazards: wnExhSum.SubtreeHazardFlags)
                        && !HotEconomicUpperBounds.TryComputeNodePaidTrackUpperBound(
                            68, 85, 0, 0, 0, 0, 0, 0, in wnPaidPol, out _, out _, subtreeHazards: wnExhSum.SubtreeHazardFlags),
                        $"Suite 7 (Opt1-5e): after WHITE_NOISE resolves clean, ZeroPaid may bound while Paid with hazardous POWER_POTION MUST remain Unbounded (flags={wnExhSum.SubtreeHazardFlags}).");

                    // Opt1-6: Clean-parent monotone inheritance + dirty-parent lazy micro-step deferral & boundary/hazard-clear rescan invariants
                    CombatHotState microPlayChild = wnExhausted;
                    bool cleanNonPotInherit = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        HotSubtreeHazardFlags.Scanned, in wnExhausted, in microPlayChild,
                        HotActionKind.PlayCard, isTurnOrSetupBoundary: false, hasChoices: false, hasActiveCertifiedIncumbent: true);
                    bool cleanPotMustRescan = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        HotSubtreeHazardFlags.Scanned, in wnExhausted, in microPlayChild,
                        HotActionKind.UsePotion, isTurnOrSetupBoundary: false, hasChoices: false, hasActiveCertifiedIncumbent: true);
                    bool dirtyNoIncumbentDefer = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        wnLiveFlags, in wnState, in wnState,
                        HotActionKind.PlayCard, isTurnOrSetupBoundary: false, hasChoices: false, hasActiveCertifiedIncumbent: false);
                    bool dirtyTurnBoundaryMustRescan = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        wnLiveFlags, in wnState, in wnState,
                        HotActionKind.EndTurn, isTurnOrSetupBoundary: true, hasChoices: false, hasActiveCertifiedIncumbent: false);
                    bool dirtyPlainPlayWithIncumbentDefer = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        wnLiveFlags, in wnState, in wnState,
                        HotActionKind.PlayCard, isTurnOrSetupBoundary: false, hasChoices: false, hasActiveCertifiedIncumbent: true);
                    bool dirtyExhaustWithIncumbentMustRescan = HotParallelExpander.CanLazyInheritSubtreeHazards(
                        wnLiveFlags, in wnState, in wnExhausted,
                        HotActionKind.PlayCard, isTurnOrSetupBoundary: false, hasChoices: false, hasActiveCertifiedIncumbent: true);
                    Check(cleanNonPotInherit
                        && !cleanPotMustRescan
                        && dirtyNoIncumbentDefer
                        && !dirtyTurnBoundaryMustRescan
                        && dirtyPlainPlayWithIncumbentDefer
                        && !dirtyExhaustWithIncumbentMustRescan,
                        $"Suite 7 (Opt1-6): lazy subtree inheritance invariant failed (cleanNonPot={cleanNonPotInherit}, cleanPot={cleanPotMustRescan}, dirtyNoInc={dirtyNoIncumbentDefer}, dirtyTurn={dirtyTurnBoundaryMustRescan}, dirtyPlain={dirtyPlainPlayWithIncumbentDefer}, dirtyExh={dirtyExhaustWithIncumbentMustRescan}).");
                }
            }
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void RunSuite8(
                HotRootBundle fleeingMinionBundle,
                in HotSearchPolicy fleeingMinionPol,
                HotRootBundle rockCoordBundle,
                in HotSearchPolicy rockCoordPol,
                HotRootBundle burstAlchBundle,
                in HotSearchPolicy burstAlchPol,
                HotRootBundle gaHorizonBundle,
                in HotSearchPolicy gaHorizonPol,
                HotRootBundle opt2NarrowBeamBundle,
                in HotSearchPolicy opt2NarrowBeamPol,
                HotRootBundle opt2BranchTruncBundle,
                in HotSearchPolicy opt2BranchTruncPol,
                HotRootBundle forcedHighDmgBundle,
                in HotSearchPolicy forcedHighDmgPol,
                HotRootBundle paidBlockPotBundle,
                in HotSearchPolicy paidBlockPotPol,
                HotRootBundle quasarOracleBundle,
                in HotSearchPolicy quasarOraclePol,
                HotRootBundle eidolonOracleBundle,
                in HotSearchPolicy eidolonOraclePol)
            {
            // =========================================================================
            // Suite 8: Small-tree truly unpruned exhaustive oracle vs L0–L3 + policy-pruned exact full-comparator parity
            // =========================================================================
            static void AssertExactOracleParity(
                string label,
                HotRootBundle bundle,
                in HotSearchPolicy pol,
                short[] rootPotionCosts,
                bool allowPaid,
                bool allowFree)
            {
                // True exhaustive unpruned oracle: disables TT, duplicate-hand pruning, no-op potion filter,
                // post-victory turn cap, certified incumbent pruning, and upper-bound early stop!
                HotPassOutcome oracle = RunPassCustom(
                    bundle, in pol, rootPotionCosts, allowPaid, allowFree, allowForced: false, maxPotionUses: -1, dop: 1,
                    disableTt: true, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: true, disableUpperBoundEarlyStop: true,
                    disableNoOpPotionPruning: true, disablePostVictoryTurnCap: true);
                HotPassOutcome prunedDop1 = RunPassCustom(
                    bundle, in pol, rootPotionCosts, allowPaid, allowFree, allowForced: false, maxPotionUses: -1, dop: 1,
                    disableTt: false, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: false, disableUpperBoundEarlyStop: false,
                    disableNoOpPotionPruning: false, disablePostVictoryTurnCap: false);
                HotPassOutcome prunedDop4 = RunPassCustom(
                    bundle, in pol, rootPotionCosts, allowPaid, allowFree, allowForced: false, maxPotionUses: -1, dop: 4,
                    disableTt: false, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: false, disableUpperBoundEarlyStop: false,
                    disableNoOpPotionPruning: false, disablePostVictoryTurnCap: false);

                HotRouteKey oKey = oracle.BestKey;
                HotRouteKey c1Key = prunedDop1.BestKey;
                HotRouteKey c4Key = prunedDop4.BestKey;
                Check(oracle.HasVictory == prunedDop1.HasVictory && oracle.HasVictory == prunedDop4.HasVictory,
                    $"Suite 8 [{label}]: victory mismatch oracle={oracle.HasVictory}, dop1={prunedDop1.HasVictory}, dop4={prunedDop4.HasVictory}.");
                int cmp1 = HotRouteQuality.Compare(in c1Key, in oKey, in pol, includeOptionalPotionCost: true);
                int cmp4 = HotRouteQuality.Compare(in c4Key, in oKey, in pol, includeOptionalPotionCost: true);
                Check(cmp1 == 0 && cmp4 == 0 && c1Key == c4Key,
                    $"Suite 8 [{label}]: pruned route diverged from true unpruned exhaustive oracle! cmp1={cmp1}, cmp4={cmp4}, oracle=(V={(long)oKey.NetPersistentHpDeltaCenti - oKey.NetPotionOpportunityCostCenti},H={oKey.NetPersistentHpDeltaCenti},g={oKey.StrategyGoalCount},hpLost={oKey.ProjectedBattleHpLost},pot={oKey.ProjectedBattlePotionCount},t={oKey.CombatEndedTurn},eHp={oKey.EnemyHp},score={oKey.Score}), pruned=(V={(long)c1Key.NetPersistentHpDeltaCenti - c1Key.NetPotionOpportunityCostCenti},H={c1Key.NetPersistentHpDeltaCenti},g={c1Key.StrategyGoalCount},hpLost={c1Key.ProjectedBattleHpLost},pot={c1Key.ProjectedBattlePotionCount},t={c1Key.CombatEndedTurn},eHp={c1Key.EnemyHp},score={c1Key.Score}).");
            }

            // 8a: 60/90 + 5-stack RegenPotion(cost 22) vs 3-turn fight (Regen ticks 5+4+3=12 or 5+4=9; must never be falsely pruned!)
            {
                HotCardEffectOp[] ops =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef hit6 = MakeTestCard(1, "HIT6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotCardDef blk4 = MakeTestCard(2, "BLK4", CardType.Skill, TargetType.Self, cost: 1, block: 4, opStart: 1, opCount: 1);
                HotPowerDef regenPow = MakeSyntheticPowerDef(1, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotPotionDef regenPot = MakeTestPotion(1, HotCustomPotionId.RegenPotion, "REGEN_POTION", PotionRarity.Uncommon, TargetType.Self, primaryValue: 5, canHeal: true);
                HotRules r8a = BuildRichSyntheticRules([null!, hit6, blk4], ops, [null!, regenPow], [null!, regenPot], enemyDamage: 6, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState s8a = MakeBaseState(60, 90, enemyHp: 18, energy: 1, potionSlots: 1);
                s8a.Potions[0] = 1;
                HotPiles.AddCard(ref s8a, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8a, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref s8a, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref s8a, new HotCard { CardDefId = 2, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotPiles.AddCard(ref s8a, new HotCard { CardDefId = 1, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 2);
                HotSearchPolicy p8a = new(
                    60, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidHealPotionSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [2200],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindRegenPotion],
                    paidSlotHealParam: [5],
                    regenPowerDefId: 1,
                    potionCarryHp: [0, 22]);
                AssertExactOracleParity("RegenPotion-5stacks", new HotRootBundle(r8a, s8a, null), in p8a, [22], allowPaid: true, allowFree: true);
            }

            // 8b: Full belt + 9-HP drop + 9-HP Fortifier at 0 Block -> drinking Fortifier before lethal yields (0, +900) > (0, 0)!
            {
                HotCardEffectOp[] ops = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef hit10 = MakeTestCard(1, "HIT10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 1);
                HotPotionDef fortPot = MakeTestPotion(1, HotCustomPotionId.Fortifier, "FORTIFIER", PotionRarity.Uncommon, TargetType.Self);
                HotRules r8b = BuildRichSyntheticRules([null!, hit10], ops, [null!], [null!, fortPot], enemyDamage: 0, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState s8b = MakeBaseState(90, 90, enemyHp: 10, energy: 1, potionSlots: 1);
                s8b.Potions[0] = 1;
                HotPiles.AddCard(ref s8b, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotSearchPolicy p8b = new(
                    90, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0001, paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindNone], paidSlotHealParam: [0],
                    potionCarryHp: [0, 9]);
                AssertExactOracleParity("FullBelt-Fortifier-Drop9", new HotRootBundle(r8b, s8b, null), in p8b, [9], allowPaid: true, allowFree: true);
            }

            // 8c: 60/85 (5 MaxHP below 60/90 root) + IgnoreLongTermRewards=true + 9-HP FruitJuice(+5) -> exact oracle parity!
            {
                HotCardEffectOp[] ops = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef hit8 = MakeTestCard(1, "HIT8", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 8, opStart: 0, opCount: 1);
                HotPotionDef fjPot = MakeTestPotion(1, HotCustomPotionId.FruitJuice, "FRUIT_JUICE", PotionRarity.Rare, TargetType.Self, primaryValue: 5, canHeal: true);
                HotRules r8c = BuildRichSyntheticRules([null!, hit8], ops, [null!], [null!, fjPot], enemyDamage: 3, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState s8c = MakeBaseState(60, 85, enemyHp: 12, energy: 1, potionSlots: 1);
                s8c.Potions[0] = 1;
                HotPiles.AddCard(ref s8c, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8c, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotSearchPolicy p8c = new(
                    60, 90, effectivePotionPolicy: SolverPotionPolicy.Smart, ignoreLongTermRewards: true,
                    emptyRootPotionSlots: 1, beltFullAtRoot: false, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0001, paidHealPotionSlotMask: 0b0001, paidFruitJuiceSlotMask: 0b0001,
                    paidSlotMinSpendCenti: [900],
                    paidSlotHealKind: [HotEconomicUpperBounds.HealKindFruitJuice], paidSlotHealParam: [5],
                    potionCarryHp: [0, 9]);
                AssertExactOracleParity("FruitJuice-MaxHpDeficit", new HotRootBundle(r8c, s8c, null), in p8c, [9], allowPaid: true, allowFree: true);
            }

            // 8d: BurningBlood 90/90 0-dmg vs 1-dmg two-route fight exact oracle parity!
            {
                HotCardEffectOp[] ops =
                [
                    new HotCardEffectOp(HotCardOpKind.LoseHp, HotCardOpFlags.LiteralAmount, arg0: 1),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                ];
                HotCardDef c1 = MakeTestCard(1, "SELF_PING_10", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 10, opStart: 0, opCount: 2);
                HotCardDef c2 = MakeTestCard(2, "CLEAN_A", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 2, opCount: 1);
                HotCardDef c3 = MakeTestCard(3, "CLEAN_B", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 5, opStart: 2, opCount: 1);
                PostCombatRelicHealProfile bb6 = new(6, 0, 0);
                HotRules r8d = BuildRichSyntheticRules([null!, c1, c2, c3], ops, [null!], [null!], enemyDamage: 0, postHeal: bb6, baseMaxEnergy: 2);
                CombatHotState s8d = MakeBaseState(90, 90, enemyHp: 10, energy: 2);
                HotPiles.AddCard(ref s8d, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8d, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref s8d, new HotCard { CardDefId = 3, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2);
                HotSearchPolicy p8d = new(90, 90, postCombatRelicHeal: bb6, effectivePotionPolicy: SolverPotionPolicy.Disabled, canStopAtHpTarget: true);
                AssertExactOracleParity("BurningBlood-0vs1", new HotRootBundle(r8d, s8d, null), in p8d, [], allowPaid: false, allowFree: false);
            }

            // 8e..8g: Exact true-unpruned-oracle parity for R2-1 (EnemyHp), R2-3 (Half-empty belt Burst Alchemize), R2-4 (Turn-3 GeneticAlgorithm)!
            AssertExactOracleParity("EscapingPrimary-MinionEnemyHp", fleeingMinionBundle, in fleeingMinionPol, [], allowPaid: false, allowFree: false);
            AssertExactOracleParity("HalfEmptyBelt-BurstAlchemize", burstAlchBundle, in burstAlchPol, [9, -1], allowPaid: true, allowFree: true);
            AssertExactOracleParity("Turn3-ZeroWeight-GeneticAlgorithm", gaHorizonBundle, in gaHorizonPol, [], allowPaid: false, allowFree: false);

            // 8i..8j: Exact true-unpruned-oracle parity for Wave B Opt #1 (QUASAR+1 hazardous-pool resolution + Eidolon Exhaust-heal return)!
            AssertExactOracleParity("Quasar-HazardPool-SubtreeReenable", quasarOracleBundle, in quasarOraclePol, [], allowPaid: false, allowFree: false);
            AssertExactOracleParity("Eidolon-ExhaustHeal-NoFalsePrune", eidolonOracleBundle, in eidolonOraclePol, [], allowPaid: false, allowFree: false);

            // 8h: Coordinator-level Solve vs true-unpruned-oracle parity for R2-2 (POTION_SHAPED_ROCK only)
            {
                HotPassOutcome rockOracle = RunPassCustom(
                    rockCoordBundle, in rockCoordPol, [0],
                    allowPaid: true, allowFree: true, allowForced: false, maxPotionUses: -1, dop: 1,
                    disableTt: true, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: true, disableUpperBoundEarlyStop: true,
                    disableNoOpPotionPruning: true, disablePostVictoryTurnCap: true);
                CombatRootSnapshot rockRoot8h = CombatRootSnapshot.CreateSyntheticForTest(rockCoordBundle);
                SolverResult coordDop1 = HotSearchCoordinator.Solve(
                    rockRoot8h, SolverDisplayNames.CreateEmptyForTest(), new BattleDamageSnapshot(0, 0, 0, []),
                    MakeCoordinatorTestPolicy(SolverPotionPolicy.Smart, dop: 1), CancellationToken.None);
                SolverResult coordDop4 = HotSearchCoordinator.Solve(
                    rockRoot8h, SolverDisplayNames.CreateEmptyForTest(), new BattleDamageSnapshot(0, 0, 0, []),
                    MakeCoordinatorTestPolicy(SolverPotionPolicy.Smart, dop: 4), CancellationToken.None);
                HotRouteKey oKey = rockOracle.BestKey;
                HotRouteKey s1Key = HotRouteQuality.FromSolverResult(coordDop1, in rockCoordPol);
                HotRouteKey s4Key = HotRouteQuality.FromSolverResult(coordDop4, in rockCoordPol);
                Check(oKey.Won && s1Key.Won && s4Key.Won
                    && s1Key.ProjectedBattleHpLost == oKey.ProjectedBattleHpLost
                    && s4Key.ProjectedBattleHpLost == oKey.ProjectedBattleHpLost
                    && s1Key.ProjectedBattlePotionCount == oKey.ProjectedBattlePotionCount
                    && s4Key.ProjectedBattlePotionCount == oKey.ProjectedBattlePotionCount
                    && s1Key.CombatEndedTurn == oKey.CombatEndedTurn
                    && s4Key.CombatEndedTurn == oKey.CombatEndedTurn
                    && s1Key.EnemyHp == oKey.EnemyHp
                    && s4Key.EnemyHp == oKey.EnemyHp,
                    $"Suite 8 [Coordinator-RockOnly]: Solve diverged from true unpruned oracle! oracle=(hp={oKey.ProjectedBattleHpLost},pot={oKey.ProjectedBattlePotionCount},t={oKey.CombatEndedTurn}), dop1=(hp={s1Key.ProjectedBattleHpLost},pot={s1Key.ProjectedBattlePotionCount},t={s1Key.CombatEndedTurn},stop={coordDop1.StopReason}), dop4=(hp={s4Key.ProjectedBattleHpLost},pot={s4Key.ProjectedBattlePotionCount},t={s4Key.CombatEndedTurn},stop={coordDop4.StopReason}).");
            }

            // 8i: Narrow-beam truncated CertifiedCompletion vs true unpruned exhaustive oracle (DOP=1 & DOP=8)
            {
                HotPassOutcome oracleBeam = RunPassCustom(
                    opt2NarrowBeamBundle, in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    disableTt: true, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: true, disableUpperBoundEarlyStop: true,
                    disableNoOpPotionPruning: true, disablePostVictoryTurnCap: true,
                    beamWidth: 256);
                HotPassOutcome narrow1 = RunPassCustom(
                    opt2NarrowBeamBundle, in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 2);
                HotPassOutcome narrow8 = RunPassCustom(
                    opt2NarrowBeamBundle, in opt2NarrowBeamPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 8,
                    beamWidth: 2);
                HotRouteKey oKey = oracleBeam.BestKey;
                HotRouteKey n1Key = narrow1.BestKey;
                HotRouteKey n8Key = narrow8.BestKey;
                int cmp1 = HotRouteQuality.Compare(in n1Key, in oKey, in opt2NarrowBeamPol, includeOptionalPotionCost: true);
                int cmp8 = HotRouteQuality.Compare(in n8Key, in oKey, in opt2NarrowBeamPol, includeOptionalPotionCost: true);
                Check(oracleBeam.HasVictory && narrow1.HasVictory && narrow8.HasVictory
                    && narrow1.Stats.HitBeamLimit && narrow8.Stats.HitBeamLimit
                    && narrow1.StopReason == SearchStopReason.CertifiedCompletion
                    && narrow8.StopReason == SearchStopReason.CertifiedCompletion
                    && cmp1 == 0 && cmp8 == 0 && n1Key == n8Key,
                    $"Suite 8 [NarrowBeam-DroppedBound-Cert]: narrow-beam CertifiedCompletion diverged from true unpruned oracle! cmp1={cmp1}, cmp8={cmp8}, stop1={narrow1.StopReason}, stop8={narrow8.StopReason}, hitBeam={narrow1.Stats.HitBeamLimit}/{narrow8.Stats.HitBeamLimit}.");

                HotPassOutcome oracleBr = RunPassCustom(
                    opt2BranchTruncBundle, in opt2BranchTruncPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    disableTt: true, disableDuplicateHandPruning: true,
                    disableCertifiedIncumbentPruning: true, disableUpperBoundEarlyStop: true,
                    disableNoOpPotionPruning: true, disablePostVictoryTurnCap: true,
                    beamWidth: 256, maxCardBranchesPerNode: 64);
                HotPassOutcome br1 = RunPassCustom(
                    opt2BranchTruncBundle, in opt2BranchTruncPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 1,
                    beamWidth: 64, maxCardBranchesPerNode: 2);
                HotPassOutcome br8 = RunPassCustom(
                    opt2BranchTruncBundle, in opt2BranchTruncPol, [],
                    allowPaid: false, allowFree: false, allowForced: false, maxPotionUses: 0, dop: 8,
                    beamWidth: 64, maxCardBranchesPerNode: 2);
                HotRouteKey obKey = oracleBr.BestKey;
                HotRouteKey b1Key = br1.BestKey;
                HotRouteKey b8Key = br8.BestKey;
                int cmpB1 = HotRouteQuality.Compare(in b1Key, in obKey, in opt2BranchTruncPol, includeOptionalPotionCost: true);
                int cmpB8 = HotRouteQuality.Compare(in b8Key, in obKey, in opt2BranchTruncPol, includeOptionalPotionCost: true);
                Check(oracleBr.HasVictory && br1.HasVictory && br8.HasVictory
                    && br1.Stats.BranchTruncations > 0 && br8.Stats.BranchTruncations > 0
                    && br1.StopReason == SearchStopReason.CertifiedCompletion
                    && br8.StopReason == SearchStopReason.CertifiedCompletion
                    && cmpB1 == 0 && cmpB8 == 0 && b1Key == b8Key,
                    $"Suite 8 [BranchTrunc-ParentBound-Cert]: branch-truncated CertifiedCompletion diverged from true unpruned oracle! cmp1={cmpB1}, cmp8={cmpB8}, stop1={br1.StopReason}, stop8={br8.StopReason}, brTrunc={br1.Stats.BranchTruncations}/{br8.Stats.BranchTruncations}.");
            }

            // 8j: Full-belt mixed [BloodPotion, FruitJuice, RegenPotion] + 9-HP drop credit + MeatOnTheBone exact oracle parity (DOP=1 & DOP=4)!
            {
                HotCardEffectOp[] ops =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef hit8 = MakeTestCard(1, "HIT8", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 8, opStart: 0, opCount: 1);
                HotCardDef blk5 = MakeTestCard(2, "BLK5", CardType.Skill, TargetType.Self, cost: 1, block: 5, opStart: 1, opCount: 1);
                HotPowerDef regenPow = MakeSyntheticPowerDef(1, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotPotionDef bloodPot = MakeTestPotion(1, HotCustomPotionId.BloodPotion, "BLOOD_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 20, canHeal: true);
                HotPotionDef fjPot = MakeTestPotion(2, HotCustomPotionId.FruitJuice, "FRUIT_JUICE", PotionRarity.Rare, TargetType.Self, primaryValue: 5, canHeal: true);
                HotPotionDef regenPot = MakeTestPotion(3, HotCustomPotionId.RegenPotion, "REGEN_POTION", PotionRarity.Uncommon, TargetType.Self, primaryValue: 5, canHeal: true);
                PostCombatRelicHealProfile meat12 = new(UnconditionalHeal: 0, WoundedHeal: 12, WoundedHpPercent: 50);
                HotRules r8i = BuildRichSyntheticRules(
                    [null!, hit8, blk5], ops, [null!, regenPow], [null!, bloodPot, fjPot, regenPot],
                    enemyDamage: 6, postHeal: meat12, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState s8i = MakeBaseState(44, 90, enemyHp: 16, energy: 1, potionSlots: 3);
                s8i.Potions[0] = 1;
                s8i.Potions[1] = 2;
                s8i.Potions[2] = 3;
                HotPiles.AddCard(ref s8i, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8i, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref s8i, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref s8i, new HotCard { CardDefId = 2, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

                HotRelicTargetEntry meatTarget = new(RelicCounterId.MeatOnTheBone, 0xFF, 1, 1, 1, 1, 0);
                HotSearchPolicy p8iKeep = new(
                    44, 90, postCombatRelicHeal: meat12,
                    effectivePotionPolicy: SolverPotionPolicy.Smart, ignoreLongTermRewards: false,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0111, paidHealPotionSlotMask: 0b0111, paidFruitJuiceSlotMask: 0b0010,
                    paidSlotMinSpendCenti: [1200, 1600, 2200],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                    ],
                    paidSlotHealParam: [20, 5, 5],
                    relicTargets: [meatTarget],
                    regenPowerDefId: 1,
                    potionCarryHp: [0, 20, 16, 22]);
                HotSearchPolicy p8iIgnore = new(
                    44, 90, postCombatRelicHeal: meat12,
                    effectivePotionPolicy: SolverPotionPolicy.Smart, ignoreLongTermRewards: true,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0111, paidHealPotionSlotMask: 0b0111, paidFruitJuiceSlotMask: 0b0010,
                    paidSlotMinSpendCenti: [1200, 1600, 2200],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                    ],
                    paidSlotHealParam: [20, 5, 5],
                    relicTargets: [meatTarget],
                    regenPowerDefId: 1,
                    potionCarryHp: [0, 20, 16, 22]);
                HotRootBundle b8i = new(r8i, s8i, null);
                AssertExactOracleParity("MixedFullBelt-Meat-Drop9-LongTerm", b8i, in p8iKeep, [20, 16, 22], allowPaid: true, allowFree: true);
                AssertExactOracleParity("MixedFullBelt-Meat-Drop9-IgnoreLT", b8i, in p8iIgnore, [20, 16, 22], allowPaid: true, allowFree: true);
            }

            // 8k: RequireAtLeastOne with mixed [FirePotion(9), BloodPotion(20), FruitJuice(16)] exact oracle parity (DOP=1 & DOP=4)!
            {
                HotCardEffectOp[] ops = [new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage)];
                HotCardDef hit8 = MakeTestCard(1, "HIT8", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 8, opStart: 0, opCount: 1);
                HotPotionDef firePot = MakeTestPotion(1, HotCustomPotionId.FirePotion, "FIRE_POTION", PotionRarity.Common, TargetType.AnyEnemy, primaryValue: 20);
                HotPotionDef bloodPot = MakeTestPotion(2, HotCustomPotionId.BloodPotion, "BLOOD_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 20, canHeal: true);
                HotPotionDef fjPot = MakeTestPotion(3, HotCustomPotionId.FruitJuice, "FRUIT_JUICE", PotionRarity.Rare, TargetType.Self, primaryValue: 5, canHeal: true);
                HotRules r8j = BuildRichSyntheticRules([null!, hit8], ops, [null!], [null!, firePot, bloodPot, fjPot], enemyDamage: 5, baseMaxEnergy: 1, baseHandDraw: 1);
                CombatHotState s8j = MakeBaseState(72, 90, enemyHp: 16, energy: 1, potionSlots: 3);
                s8j.Potions[0] = 1;
                s8j.Potions[1] = 2;
                s8j.Potions[2] = 3;
                HotPiles.AddCard(ref s8j, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8j, new HotCard { CardDefId = 1, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotSearchPolicy p8j = new(
                    72, 90, effectivePotionPolicy: SolverPotionPolicy.RequireAtLeastOne,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 9,
                    paidOptionalSlotMask: 0b0111, paidHealPotionSlotMask: 0b0110, paidFruitJuiceSlotMask: 0b0100,
                    paidSlotMinSpendCenti: [900, 1200, 1600],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindNone,
                        HotEconomicUpperBounds.HealKindBloodPotion,
                        HotEconomicUpperBounds.HealKindFruitJuice,
                    ],
                    paidSlotHealParam: [0, 20, 5],
                    potionCarryHp: [0, 9, 20, 16]);
                AssertExactOracleParity("RequireAtLeastOne-MixedBelt", new HotRootBundle(r8j, s8j, null), in p8j, [9, 20, 16], allowPaid: true, allowFree: true);
            }

            // 8l: Dual RegenPotion(5) (live RegenPower stacking across turns!) + BloodPotion exact oracle parity (DOP=1 & DOP=4)!
            {
                HotCardEffectOp[] ops =
                [
                    new HotCardEffectOp(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
                    new HotCardEffectOp(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
                ];
                HotCardDef hit6 = MakeTestCard(1, "HIT6", CardType.Attack, TargetType.AnyEnemy, cost: 1, damage: 6, opStart: 0, opCount: 1);
                HotCardDef blk4 = MakeTestCard(2, "BLK4", CardType.Skill, TargetType.Self, cost: 1, block: 4, opStart: 1, opCount: 1);
                HotPowerDef regenPow = MakeSyntheticPowerDef(1, HotPowerId.RegenPower, HotPowerDomain.Core, "REGEN_POWER", PowerType.Buff, HotHookMask.BeforeTurnEnd);
                HotPotionDef regenPot = MakeTestPotion(1, HotCustomPotionId.RegenPotion, "REGEN_POTION", PotionRarity.Uncommon, TargetType.Self, primaryValue: 5, canHeal: true);
                HotPotionDef bloodPot = MakeTestPotion(2, HotCustomPotionId.BloodPotion, "BLOOD_POTION", PotionRarity.Common, TargetType.Self, primaryValue: 20, canHeal: true);
                HotRules r8k = BuildRichSyntheticRules([null!, hit6, blk4], ops, [null!, regenPow], [null!, regenPot, bloodPot], enemyDamage: 6, baseMaxEnergy: 1, baseHandDraw: 2);
                CombatHotState s8k = MakeBaseState(45, 90, enemyHp: 18, energy: 1, potionSlots: 3);
                s8k.Potions[0] = 1;
                s8k.Potions[1] = 1;
                s8k.Potions[2] = 2;
                HotPiles.AddCard(ref s8k, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
                HotPiles.AddCard(ref s8k, new HotCard { CardDefId = 2, CardUid = 2, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 1);
                HotPiles.AddCard(ref s8k, new HotCard { CardDefId = 1, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 0);
                HotPiles.AddCard(ref s8k, new HotCard { CardDefId = 2, CardUid = 4, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);
                HotPiles.AddCard(ref s8k, new HotCard { CardDefId = 1, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 2);
                HotSearchPolicy p8k = new(
                    45, 90, effectivePotionPolicy: SolverPotionPolicy.Smart,
                    emptyRootPotionSlots: 0, beltFullAtRoot: true, replacementHpCredit: 0,
                    paidOptionalSlotMask: 0b0111, paidHealPotionSlotMask: 0b0111,
                    paidSlotMinSpendCenti: [2200, 2200, 1200],
                    paidSlotHealKind:
                    [
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindRegenPotion,
                        HotEconomicUpperBounds.HealKindBloodPotion,
                    ],
                    paidSlotHealParam: [5, 5, 20],
                    regenPowerDefId: 1,
                    potionCarryHp: [0, 22, 20]);
                AssertExactOracleParity("DualRegen-PlusBlood-LiveStacking", new HotRootBundle(r8k, s8k, null), in p8k, [22, 22, 20], allowPaid: true, allowFree: true);
            }

            // 8m..8n: Exact true-unpruned-oracle parity for Opt4 forced high-damage turn & paid BlockPotion counterexample (DOP=1 & DOP=4)!
            AssertExactOracleParity("Opt4-ForcedHighDamageTurn-ZeroPaid", forcedHighDmgBundle, in forcedHighDmgPol, [], allowPaid: false, allowFree: false);
            AssertExactOracleParity("Opt4-PaidBlockPotion-Counterexample", paidBlockPotBundle, in paidBlockPotPol, [9], allowPaid: true, allowFree: true);
            }
        }
    }

    private static void VerifyMeltedWaxPaperRelics()
    {
        HotCardDef[] cards =
        [
            null!,
            MakeSyntheticCardDef(1, "STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, baseDamage: 8, upgradedDamage: 10),
        ];
        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.VulnerablePower, HotPowerDomain.Core, "VULNERABLE_POWER", PowerType.Debuff, HotHookMask.ModifyDamageMultiplicative),
            MakeSyntheticPowerDef(2, HotPowerId.WeakPower, HotPowerDomain.Core, "WEAK_POWER", PowerType.Debuff, HotHookMask.ModifyDamageMultiplicative),
        ];
        HotExecScratch scratch = new();

        // Melted wax relics are excluded from ActiveRelics/HasActiveRelicByRelicId,
        // yet STS2 VulnerablePower/WeakPower read Player.GetRelic<PaperPhrog/PaperKrane>() ignoring IsMelted.
        HotRules baseRules = BuildSyntheticCombatRules(cards, powers);
        HotRules phrogRules = BuildSyntheticCombatRules(cards, powers, hasPaperFrog: true);
        HotRules kraneRules = BuildSyntheticCombatRules(cards, powers, hasPaperKraneRelic: true);

        Check(!baseRules.HasPaperPhrog && !baseRules.HasPaperKrane, "Baseline rules unexpectedly reported Paper relics.");
        Check(phrogRules.HasPaperPhrog && !phrogRules.HasRelic(HotRelicId.PaperPhrog),
            "Melted PaperPhrog must enable HasPaperPhrog even when absent from ActiveRelics.");
        Check(kraneRules.HasPaperKrane && !kraneRules.HasRelic(HotRelicId.PaperKrane),
            "Melted PaperKrane must enable HasPaperKrane even when absent from ActiveRelics.");

        // 1. PaperPhrog: 8 base dmg into Vulnerable enemy -> 14 (1.75x) vs baseline 12 (1.5x).
        CombatHotState sBaseVuln = CreateSyntheticPlayerTurnState(enemyHp: 100);
        HotColdSidecar? cBaseVuln = null;
        HotCombatEngine.ApplyPowerById(ref sBaseVuln, ref cBaseVuln, baseRules, scratch, 3, 0, HotPowerId.VulnerablePower, 2);
        HotCombatEngine.ExecuteDealerSingleTargetAttack(ref sBaseVuln, ref cBaseVuln, baseRules, scratch, dealerSlot: 0, cardIdx: -1, cardDefId: 1, targetEnemySlot: 0, baseDamage: 8, hits: 1, powered: true);
        Check(sBaseVuln.Enemies[0].Vital.CurrentHp == 88,
            $"Baseline Vulnerable attack expected HP=88 (12 dmg), got {sBaseVuln.Enemies[0].Vital.CurrentHp}.");

        CombatHotState sPhrog = CreateSyntheticPlayerTurnState(enemyHp: 100);
        HotColdSidecar? cPhrog = null;
        HotCombatEngine.ApplyPowerById(ref sPhrog, ref cPhrog, phrogRules, scratch, 3, 0, HotPowerId.VulnerablePower, 2);
        HotCombatEngine.ExecuteDealerSingleTargetAttack(ref sPhrog, ref cPhrog, phrogRules, scratch, dealerSlot: 0, cardIdx: -1, cardDefId: 1, targetEnemySlot: 0, baseDamage: 8, hits: 1, powered: true);
        Check(sPhrog.Enemies[0].Vital.CurrentHp == 86,
            $"Melted PaperPhrog Vulnerable attack expected HP=86 (14 dmg), got {sPhrog.Enemies[0].Vital.CurrentHp}.");

        // 2. PaperKrane: Weak enemy 10 base dmg into Player -> 6 (0.60x) vs baseline 7 (0.75x).
        CombatHotState sBaseWeak = CreateSyntheticPlayerTurnState(enemyHp: 100);
        HotColdSidecar? cBaseWeak = null;
        HotCombatEngine.ApplyPowerById(ref sBaseWeak, ref cBaseWeak, baseRules, scratch, 3, 0, HotPowerId.WeakPower, 2);
        HotCombatEngine.DealDamage(ref sBaseWeak, ref cBaseWeak, baseRules, scratch, dealerSlot: 3, targetSlot: 0, baseDamage: 10, isPoweredAttack: true);
        Check(sBaseWeak.Player.CurrentHp == 73,
            $"Baseline Weak enemy attack expected Player HP=73 (7 dmg), got {sBaseWeak.Player.CurrentHp}.");

        CombatHotState sKrane = CreateSyntheticPlayerTurnState(enemyHp: 100);
        HotColdSidecar? cKrane = null;
        HotCombatEngine.ApplyPowerById(ref sKrane, ref cKrane, kraneRules, scratch, 3, 0, HotPowerId.WeakPower, 2);
        HotCombatEngine.DealDamage(ref sKrane, ref cKrane, kraneRules, scratch, dealerSlot: 3, targetSlot: 0, baseDamage: 10, isPoweredAttack: true);
        Check(sKrane.Player.CurrentHp == 74,
            $"Melted PaperKrane Weak enemy attack expected Player HP=74 (6 dmg), got {sKrane.Player.CurrentHp}.");
    }

    private static void VerifyHiddenDaggersDampenRemovalUpgradesShivs()
    {
        HotCardDef hiddenDaggersDef = new()
        {
            DefId = 1,
            CanonicalDefId = 1,
            CardId = HotCustomCardId.HiddenDaggers,
            CustomCardId = HotCustomCardId.HiddenDaggers,
            Domain = HotCardDomain.Silent,
            Entry = "HIDDEN_DAGGERS",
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
            BaseMagic = 2,
            UpgradedMagic = 2,
            BaseHits = 1,
            UpgradedHits = 1,
            HookMask = HotHookMask.None,
            CanHealPlayer = false,
            CanGenerateUnknown = false,
            SetupWeight = 0,
            OpStart = 0,
            OpCount = 0,
            CalcVarKind = 0,
            CustomHandlerId = (ushort)HotCustomCardId.HiddenDaggers,
            OrderedVarNames = ["Cards", "Shivs"],
            BaseVarValues = [2m, 2m],
            UpgradedVarValues = [2m, 2m],
            IsAllowedInBlitz = true,
            MaxUpgradeLevel = 1,
        };
        HotCardDef mementoMoriDef = MakeSyntheticCardDef(
            2, "MEMENTO_MORI", CardType.Attack, TargetType.RandomEnemy, 1,
            baseDamage: 8, upgradedDamage: 10,
            cardId: HotCustomCardId.MementoMori, domain: HotCardDomain.Silent);
        HotCardDef shivDef = new()
        {
            DefId = 3,
            CanonicalDefId = 3,
            CardId = HotCustomCardId.Shiv,
            CustomCardId = HotCustomCardId.Shiv,
            Domain = HotCardDomain.Silent,
            Entry = "SHIV",
            Type = CardType.Attack,
            Target = TargetType.AnyEnemy,
            BaseCost = 0,
            UpgradedCost = 0,
            BaseStarCost = -1,
            BaseKeywords = (byte)HotCardKeywordMask.Exhaust,
            BaseDamage = 4,
            UpgradedDamage = 6,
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
            CustomHandlerId = (ushort)HotCustomCardId.Shiv,
            OrderedVarNames = [],
            BaseVarValues = [],
            UpgradedVarValues = [],
            IsAllowedInBlitz = true,
            MaxUpgradeLevel = 1,
            IsShivTag = true,
        };

        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.DampenPower, HotPowerDomain.Enemy, "DAMPEN_POWER", PowerType.Debuff, HotHookMask.AfterDeath),
        ];
        HotRules rules = BuildSyntheticCombatRules([null!, hiddenDaggersDef, mementoMoriDef, shivDef], powers);
        HotExecScratch scratch = new();

        CombatHotState BuildState(bool useColdEntries, out HotColdSidecar? cold)
        {
            CombatHotState st = CreateSyntheticPlayerTurnState(enemyHp: 5);
            // Add surviving E1 so killing E0 (MagiKnight) keeps combat ongoing while HiddenDaggers generates Shivs.
            st.EnemyCount = 2;
            st.RosterCount = 2;
            st.ActiveEnemyRoster[0] = 0;
            st.ActiveEnemyRoster[1] = 1;
            st.Enemies[1] = new HotEnemy
            {
                Vital = new HotCreature
                {
                    CurrentHp = 50,
                    MaxHp = 50,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                    SlotIdx = 4,
                },
            };
            st.Powers[0] = new HotPower
            {
                PowerDefId = 1,
                OwnerSlot = 0,
                ApplierSlot = 3,
                Amount = 1,
                Aux0 = 1 << 0, // E0 = MagiKnight Dampen caster
            };
            st.PowerCount = 1;
            st.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in st, rules);

            HotPiles.AddCard(ref st, new HotCard
            {
                CardDefId = 1,
                CardUid = 1,
                UpgradeLevel = 0,
                DampenOrigUpg = 1,
                BaseEnergyCost = 0,
                BaseStarCost = -1,
            }, HotPileKind.Hand, st.HandCount);
            HotPiles.AddCard(ref st, new HotCard
            {
                CardDefId = 2,
                CardUid = 2,
                UpgradeLevel = 0,
                DampenOrigUpg = 1,
                BaseEnergyCost = 1,
                BaseStarCost = -1,
                LocalKeywordsMask = HotCardKeywordMask.Sly,
                Flags = HotCardFlags.IsSlyThisTurn,
            }, HotPileKind.Hand, st.HandCount);

            cold = useColdEntries
                ? new HotColdSidecar(DampenEntries: [new HotDampenEntry(1, 1, 0), new HotDampenEntry(2, 1, 0)])
                : null;
            return st;
        }

        // Warmup + 0-alloc check on inline DampenOrigUpg path
        CombatHotState warm = BuildState(useColdEntries: false, out HotColdSidecar? warmCold);
        _ = HotCombatEngine.Step(ref warm, ref warmCold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1));

        CombatHotState sInline = BuildState(useColdEntries: false, out HotColdSidecar? coldInline);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        HotStepResult resInline = HotCombatEngine.Step(ref sInline, ref coldInline, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        void AssertResult(in CombatHotState st, HotStepResult res, string tag)
        {
            Check(res.Executed && !res.NeedsChoice, $"HiddenDaggers ({tag}) did not execute cleanly.");
            Check((st.Enemies[0].Vital.Flags & HotCreatureFlags.Alive) == 0,
                $"HiddenDaggers ({tag}) expected MagiKnight (E0) to die to Sly MementoMori.");
            Check((st.Enemies[1].Vital.Flags & HotCreatureFlags.Alive) != 0 && st.Enemies[1].Vital.CurrentHp == 50,
                $"HiddenDaggers ({tag}) expected surviving E1 at 50 HP.");
            Check(HotCombatEngine.GetPowerAmountById(in st, rules, 0, HotPowerId.DampenPower) == 0,
                $"HiddenDaggers ({tag}) expected DampenPower removed.");
            Check(st.HandCount == 2, $"HiddenDaggers ({tag}) expected 2 generated Shivs in Hand, got {st.HandCount}.");
            for (int h = 0; h < 2; h++)
            {
                Check(st.Cards[h].CardDefId == 3 && st.Cards[h].UpgradeLevel == 1,
                    $"HiddenDaggers ({tag}) expected Hand[{h}] to be SHIV+1, got defId={st.Cards[h].CardDefId} upg={st.Cards[h].UpgradeLevel}.");
            }
            int hdIdx = HotCombatEngine.FindCardIndexByUid(in st, HotPileKind.Discard, 1);
            Check(hdIdx >= 0 && st.Cards[hdIdx].UpgradeLevel == 1,
                $"HiddenDaggers ({tag}) expected played HiddenDaggers restored to +1 in Discard.");
        }

        Check(allocAfter - allocBefore == 0,
            $"HiddenDaggers+Sly Dampen removal allocated {allocAfter - allocBefore} bytes (expected 0).");
        AssertResult(in sInline, resInline, "inline");

        // Exact live HotColdSidecar.DampenEntries path (matches 80ff3aac)
        CombatHotState sCold = BuildState(useColdEntries: true, out HotColdSidecar? coldSidecar);
        HotStepResult resCold = HotCombatEngine.Step(ref sCold, ref coldSidecar, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1));
        AssertResult(in sCold, resCold, "coldSidecar");
        Check(coldSidecar == null, "Expected DampenEntries sidecar to be cleared after DampenPower removal.");
    }

    private static void VerifyIllusionRevivingEnemyRetiresPiercingWailWithoutRestoringStrength()
    {
        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.IllusionPower, HotPowerDomain.Core, "ILLUSION_POWER", PowerType.Buff, HotHookMask.AfterDeath | HotHookMask.BeforeDamageReceived | HotHookMask.AfterCombatEnd),
            MakeSyntheticPowerDef(2, HotPowerId.MinionPower, HotPowerDomain.Enemy, "MINION_POWER", PowerType.Buff, HotHookMask.None),
            MakeSyntheticPowerDef(3, HotPowerId.StrengthPower, HotPowerDomain.Core, "STRENGTH_POWER", PowerType.Buff, HotHookMask.ModifyDamageAdditive),
            MakeSyntheticPowerDef(4, HotPowerId.PiercingWailPower, HotPowerDomain.Core, "PIERCING_WAIL_POWER", PowerType.Debuff, HotHookMask.AfterTurnEnd),
            MakeSyntheticPowerDef(5, HotPowerId.ThornsPower, HotPowerDomain.Core, "THORNS_POWER", PowerType.Buff, HotHookMask.BeforeDamageReceived),
        ];

        HotMonsterDef idleEnemyDef = new()
        {
            DefId = 1,
            MonsterId = HotMonsterId.None,
            Entry = "THE_OBSCURA",
            TypeName = "TheObscura",
            StateKind = HotMonsterStateKind.None,
            MachineIndex = 0,
        };
        HotMonsterDef paraFrightDef = new()
        {
            DefId = 2,
            MonsterId = HotMonsterId.Parafright,
            Entry = "PARAFRIGHT",
            TypeName = "Parafright",
            StateKind = HotMonsterStateKind.None,
            MachineIndex = 1,
        };

        HotMonsterNode idleNode = new()
        {
            NodeId = 0,
            MoveId = "IDLE_MOVE",
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = 0,
            Repeats = 0,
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
        HotMonsterNode attackNode = new()
        {
            NodeId = 0,
            MoveId = "SLASH_MOVE",
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = 8,
            Repeats = 1,
            Attacks = [new HotMonsterAttack(8, 1)],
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

        HotMonsterMachine[] machines =
        [
            new HotMonsterMachine
            {
                MonsterDefId = 1,
                MonsterEntry = "THE_OBSCURA",
                InitialNode = 0,
                Nodes = [idleNode],
                NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["IDLE_MOVE"] = 0 },
            },
            new HotMonsterMachine
            {
                MonsterDefId = 2,
                MonsterEntry = "PARAFRIGHT",
                InitialNode = 0,
                Nodes = [attackNode],
                NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["SLASH_MOVE"] = 0 },
            },
        ];

        HotRules rules = BuildSyntheticCombatRules(
            [null!],
            powers,
            monsters: [null!, idleEnemyDef, paraFrightDef],
            machines: machines);
        HotExecScratch scratch = new();

        CombatHotState BuildState()
        {
            CombatHotState st = CreateSyntheticPlayerTurnState(enemyHp: 50);
            st.Player.CurrentHp = 60;
            st.Player.MaxHp = 60;
            st.Player.Block = 10;

            st.EnemyCount = 2;
            st.RosterCount = 2;
            st.ActiveEnemyRoster[0] = 0;
            st.ActiveEnemyRoster[1] = 1;
            st.Enemies[0].MonsterDefId = 1;
            st.Enemies[0].CurrentMoveNode = 0;
            st.Enemies[1] = new HotEnemy
            {
                Vital = new HotCreature
                {
                    CurrentHp = 4,
                    MaxHp = 40,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                    SlotIdx = 4,
                },
                MonsterDefId = 2,
                CurrentMoveNode = 0,
            };

            HotColdSidecar? initCold = null;
            HotCombatEngine.ApplyPowerById(ref st, ref initCold, rules, scratch, 0, 0, HotPowerId.ThornsPower, 6);
            HotCombatEngine.ApplyPowerById(ref st, ref initCold, rules, scratch, 4, 4, HotPowerId.IllusionPower, 1);
            HotCombatEngine.ApplyPowerById(ref st, ref initCold, rules, scratch, 4, 0, HotPowerId.PiercingWailPower, 6);
            st.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in st, rules);
            return st;
        }

        // Warmup + 0-alloc check on EndTurn (Thorns kills Parafright -> IllusionPower Reviving -> AfterSideTurnEnd retires PiercingWail without restoring Strength)
        CombatHotState warm = BuildState();
        HotColdSidecar? warmCold = null;
        _ = HotCombatEngine.Step(ref warm, ref warmCold, rules, scratch, new HotAction(HotActionKind.EndTurn, 0, -1));

        CombatHotState s = BuildState();
        HotColdSidecar? cold = null;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        HotStepResult res = HotCombatEngine.Step(ref s, ref cold, rules, scratch, new HotAction(HotActionKind.EndTurn, 0, -1));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Check(res.Executed && !res.NeedsChoice, "IllusionPower EndTurn did not execute cleanly.");
        Check(allocAfter - allocBefore == 0,
            $"IllusionPower 0-HP PiercingWail retirement allocated {allocAfter - allocBefore} bytes (expected 0).");
        Check(s.Enemies[1].Vital.CurrentHp == 0
            && (s.Enemies[1].Vital.Flags & HotCreatureFlags.Alive) == 0
            && (s.Enemies[1].Vital.Flags & HotCreatureFlags.ActiveInRoster) != 0
            && s.Enemies[1].DeathPhase == HotDeathPhase.Reviving,
            $"Expected Parafright to be 0-HP ActiveInRoster Reviving, got hp={s.Enemies[1].Vital.CurrentHp}, flags={s.Enemies[1].Vital.Flags}, phase={s.Enemies[1].DeathPhase}.");
        int pw = HotCombatEngine.GetPowerAmountById(in s, rules, 4, HotPowerId.PiercingWailPower);
        int str = HotCombatEngine.GetPowerAmountById(in s, rules, 4, HotPowerId.StrengthPower);
        int ill = HotCombatEngine.GetPowerAmountById(in s, rules, 4, HotPowerId.IllusionPower);
        Check(pw == 0, $"Expected PiercingWailPower retired (0) on 0-HP reviving Illusion enemy, got {pw}.");
        Check(str == -6, $"Expected StrengthPower to remain -6 (blocked while reviving), got {str}.");
        Check(ill == 1, $"Expected IllusionPower to remain 1, got {ill}.");
    }

    private static void VerifyEnergyCarryoverRelics()
    {
        VerifyPaelsTearsCycle2445();
        VerifyIceCreamBank009Whirlwind();
        VerifyEnergyRelicKernelAndZeroAlloc();
    }

    private static HotMonsterNode MakeLinearMoveNode(short nodeId, string moveId, int damage, int repeats, short nextNode)
        => new()
        {
            NodeId = nodeId,
            MoveId = moveId,
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = damage,
            Repeats = repeats,
            Attacks = damage > 0 && repeats > 0 ? [new HotMonsterAttack((short)damage, (byte)repeats)] : [],
            NextNode = nextNode,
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

    private static HotRules BuildSyntheticEnergyRelicRules(
        HotCardDef[] cards,
        HotPowerDef[] powers,
        HotRelicId[] activeRelicIds,
        HotMonsterMachine[] machines,
        int enemyCount,
        int baseMaxEnergy = 3,
        int baseHandDraw = 5)
    {
        int maxCardEnum = Enum.GetValues<HotCustomCardId>().Max(static x => (int)x);
        ushort[] cardDefIdByCardId = new ushort[maxCardEnum + 1];
        Dictionary<string, ushort> cardByEntry = new(StringComparer.Ordinal);
        for (int i = 1; i < cards.Length; i++)
        {
            HotCardDef c = cards[i];
            if (c.CardId != HotCustomCardId.None)
                cardDefIdByCardId[(int)c.CardId] = c.DefId;
            cardByEntry[c.Entry] = c.DefId;
        }

        int maxPowerEnum = Enum.GetValues<HotPowerId>().Max(static x => (int)x);
        ushort[] powerDefIdByPowerId = new ushort[maxPowerEnum + 1];
        Dictionary<string, ushort> powerByEntry = new(StringComparer.Ordinal);
        for (int i = 1; i < powers.Length; i++)
        {
            HotPowerDef p = powers[i];
            if (p.PowerId != HotPowerId.None)
                powerDefIdByPowerId[(int)p.PowerId] = p.DefId;
            powerByEntry[p.Entry] = p.DefId;
        }

        HotRelicDef[] relics = new HotRelicDef[activeRelicIds.Length + 1];
        ushort[] activeRelicDefIds = new ushort[activeRelicIds.Length];
        HotActiveRelic[] activeRelics = new HotActiveRelic[activeRelicIds.Length];
        Dictionary<ushort, byte> relicDefIdToStateSlot = new();
        Dictionary<string, ushort> relicByEntry = new(StringComparer.Ordinal);
        int maxRelicEnum = (int)HotRelicId.Count;
        ushort[] relicDefIdByRelicId = new ushort[maxRelicEnum];
        byte[] relicStateSlotByRelicId = new byte[maxRelicEnum];
        Array.Fill(relicStateSlotByRelicId, (byte)0xFF);
        bool[] hasActiveRelicByRelicId = new bool[maxRelicEnum];
        List<byte> statefulOrder = [];
        List<byte> trackedOrder = [];
        byte nextStateSlot = 0;

        for (int i = 0; i < activeRelicIds.Length; i++)
        {
            HotRelicId rid = activeRelicIds[i];
            HotRelicCatalogEntry cat = HotRelicCatalog.Get(rid);
            ushort defId = (ushort)(i + 1);
            byte stateSlot = (cat.IsStateful || cat.IsTracked) ? nextStateSlot++ : (byte)0xFF;
            HotRelicSpecialKind special = rid switch
            {
                HotRelicId.PaelsTears => HotRelicSpecialKind.PaelsTears,
                HotRelicId.PaelsEye => HotRelicSpecialKind.PaelsEye,
                _ => HotRelicSpecialKind.None,
            };
            relics[defId] = new HotRelicDef
            {
                DefId = defId,
                RelicId = rid,
                Entry = cat.Entry,
                HookMask = cat.HookMask,
                IsStateful = cat.IsStateful,
                IsTracked = cat.IsTracked,
                CanHealPlayer = cat.CanHealPlayer,
                CanGenerateUnknown = cat.CanGenerateUnknown,
                SpecialKind = special,
            };
            activeRelicDefIds[i] = defId;
            activeRelics[i] = new HotActiveRelic(defId, stateSlot);
            if (stateSlot != 0xFF)
                relicDefIdToStateSlot[defId] = stateSlot;
            relicByEntry[cat.Entry] = defId;
            relicDefIdByRelicId[(int)rid] = defId;
            relicStateSlotByRelicId[(int)rid] = stateSlot;
            hasActiveRelicByRelicId[(int)rid] = true;
            if (cat.IsStateful)
                statefulOrder.Add((byte)i);
            if (cat.IsTracked)
                trackedOrder.Add((byte)i);
        }

        byte[][] relicHooksByBit = new byte[64][];
        ulong staticRelicHookMask = 0UL;
        for (int b = 0; b < 64; b++)
        {
            ulong bit = 1UL << b;
            List<byte> subs = [];
            for (int i = 0; i < activeRelicDefIds.Length; i++)
            {
                if (((ulong)relics[activeRelicDefIds[i]].HookMask & bit) != 0)
                {
                    subs.Add((byte)i);
                    staticRelicHookMask |= bit;
                }
            }
            relicHooksByBit[b] = subs.ToArray();
        }

        HotMonsterDef[] monsters = new HotMonsterDef[machines.Length + 1];
        Dictionary<string, ushort> monsterByEntry = new(StringComparer.Ordinal);
        for (int i = 0; i < machines.Length; i++)
        {
            ushort defId = (ushort)(i + 1);
            monsters[defId] = new HotMonsterDef
            {
                DefId = defId,
                MonsterId = HotMonsterId.None,
                Entry = machines[i].MonsterEntry,
                TypeName = machines[i].MonsterEntry,
                StateKind = HotMonsterStateKind.None,
                MachineIndex = i,
            };
            monsterByEntry[machines[i].MonsterEntry] = defId;
        }

        string[] slotNames = new string[enemyCount];
        string[] monsterEntries = new string[enemyCount];
        for (int e = 0; e < enemyCount; e++)
        {
            slotNames[e] = $"E{e}";
            monsterEntries[e] = machines.Length > 0 ? machines[0].MonsterEntry : "SYNTHETIC_ENEMY";
        }

        bool[] supCards = new bool[cards.Length];
        Array.Fill(supCards, true);
        bool[] supPowers = new bool[powers.Length];
        Array.Fill(supPowers, true);
        bool[] supRelics = new bool[relics.Length];
        Array.Fill(supRelics, true);
        bool[] supMonsters = new bool[monsters.Length];
        Array.Fill(supMonsters, true);

        HotCardEffectOp[] effectOps =
        [
            new(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage | HotCardOpFlags.UseCardHits),
            new(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
        ];

        return new HotRules
        {
            Cards = cards,
            Powers = powers,
            Relics = relics,
            Potions = [null!],
            Orbs = [null!],
            Enchantments = [null!],
            Afflictions = [null!],
            Monsters = monsters,
            EffectOps = effectOps,
            MonsterMachines = machines,
            CardDefIdByCardId = cardDefIdByCardId,
            PowerDefIdByPowerId = powerDefIdByPowerId,
            RelicDefIdByRelicId = relicDefIdByRelicId,
            RelicStateSlotByRelicId = relicStateSlotByRelicId,
            HasActiveRelicByRelicId = hasActiveRelicByRelicId,
            ActiveRelicDefIds = activeRelicDefIds,
            ActiveRelics = activeRelics,
            StatefulRelicOrder = statefulOrder.ToArray(),
            TrackedRelicOrder = trackedOrder.ToArray(),
            RelicHooksByBit = relicHooksByBit,
            RelicDefIdToStateSlot = relicDefIdToStateSlot,
            StaticRelicHookMask = staticRelicHookMask,
            RulesSnapshot = new HotCombatRulesSnapshot(GameMode.Standard, 0, 0, null),
            MaxHandSize = 10,
            EncounterGoldForfeited = false,
            BaseMaxEnergy = baseMaxEnergy,
            BaseHandDraw = baseHandDraw,
            EnemySlotNames = slotNames,
            EnemyMonsterEntries = monsterEntries,
            RootPets = [],
            RootAllyOwnerSlots = [],
            CoverageManifest = new HotCoverageManifest
            {
                SupportedCardDefs = supCards,
                SupportedPowerDefs = supPowers,
                SupportedRelicDefs = supRelics,
                SupportedMonsterDefs = supMonsters,
                IsRootFullySupported = true,
                UnsupportedReasons = [],
            },
            CardDefIdByEntry = cardByEntry,
            PowerDefIdByEntry = powerByEntry,
            RelicDefIdByEntry = relicByEntry,
            MonsterDefIdByEntry = monsterByEntry,
        };
    }

    private static HotCardDef MakeEnergyTestCardDef(
        ushort defId,
        string entry,
        CardType type,
        TargetType target,
        sbyte baseCost,
        short baseDamage = 0,
        short baseBlock = 0,
        HotCustomCardId cardId = HotCustomCardId.None)
        => new()
        {
            DefId = defId,
            CanonicalDefId = defId,
            CardId = cardId,
            CustomCardId = cardId,
            Domain = HotCardDomain.Ironclad,
            Entry = entry,
            Type = type,
            Rarity = CardRarity.Common,
            Target = target,
            BaseCost = baseCost,
            UpgradedCost = baseCost,
            BaseStarCost = -1,
            BaseKeywords = 0,
            BaseDamage = baseDamage,
            UpgradedDamage = baseDamage,
            BaseBlock = baseBlock,
            UpgradedBlock = baseBlock,
            BaseMagic = 0,
            UpgradedMagic = 0,
            BaseHits = 1,
            UpgradedHits = 1,
            HookMask = HotHookMask.None,
            CanHealPlayer = false,
            CanGenerateUnknown = false,
            SetupWeight = 0,
            OpStart = cardId != HotCustomCardId.None ? 0 : (baseBlock > 0 ? 1 : 0),
            OpCount = cardId != HotCustomCardId.None ? (byte)0 : (byte)(baseBlock > 0 || baseDamage > 0 ? 1 : 0),
            CalcVarKind = 0,
            CustomHandlerId = (ushort)cardId,
            OrderedVarNames = [],
            BaseVarValues = [],
            UpgradedVarValues = [],
            IsAllowedInBlitz = true,
            GainsBlock = baseBlock > 0,
            IsStrikeTag = entry.StartsWith("STRIKE", StringComparison.Ordinal),
            IsDefendTag = entry.StartsWith("DEFEND", StringComparison.Ordinal),
        };

    private static void VerifyPaelsTearsCycle2445()
    {
        // Synthetic Test A (Report 5.4.1):
        // Player 10/70 HP, 3 BaseMaxEnergy, PaelsTears.
        // Deterministic T1..T4 hands are each [Defend(1,5), Defend(1,5), Heavy(2,16), Strike(1,6), Strike(1,6)].
        // Single 58 HP enemy: T1-T3 hits 10, T4 hits 99 (lethal).
        // Without PaelsTears (3,3,3,3), max damage while surviving T1-T3 is <=50 < 58 -> unwinnable.
        // With PaelsTears (2,4,4,5): T1 2 Defend + keep 1E -> T2 (5E) 2 Defend + Heavy(16) + keep 1E ->
        //   T3 (5E) 2 Defend + Heavy(16) + keep 1E -> T4 (5E) Heavy(16)+Strike(6)+Strike(6)=28 >= 26 -> 0 HP loss T4 win!
        HotCardDef[] cards =
        [
            null!,
            MakeEnergyTestCardDef(1, "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, baseCost: 1, baseBlock: 5),
            MakeEnergyTestCardDef(2, "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, baseCost: 1, baseDamage: 6),
            MakeEnergyTestCardDef(3, "HEAVY_ATTACK", CardType.Attack, TargetType.AnyEnemy, baseCost: 2, baseDamage: 16),
        ];
        HotMonsterMachine machine = new()
        {
            MonsterDefId = 1,
            MonsterEntry = "PAELS_TEARS_DUMMY",
            InitialNode = 0,
            Nodes =
            [
                MakeLinearMoveNode(0, "T1_HIT", 10, 1, 1),
                MakeLinearMoveNode(1, "T2_HIT", 10, 1, 2),
                MakeLinearMoveNode(2, "T3_HIT", 10, 1, 3),
                MakeLinearMoveNode(3, "T4_NUKE", 99, 1, 3),
            ],
            NodeById = new Dictionary<string, short>(StringComparer.Ordinal)
            {
                ["T1_HIT"] = 0, ["T2_HIT"] = 1, ["T3_HIT"] = 2, ["T4_NUKE"] = 3,
            },
        };

        HotRootBundle BuildBundle(bool withPaelsTears)
        {
            HotRelicId[] relics = withPaelsTears ? [HotRelicId.PaelsTears] : [];
            HotRules rules = BuildSyntheticEnergyRelicRules(cards, [null!], relics, [machine], enemyCount: 1);
            CombatHotState s = default;
            s.ActiveHookMask = rules.StaticRelicHookMask;
            s.CombatFlags = HotCombatFlags.IsInProgress;
            s.CurrentSide = HotCombatSide.Player;
            s.PlayerPhase = (byte)PlayerTurnPhase.Play;
            s.RoundNumber = 1;
            s.PlayerTurnNumber = 1;
            s.Energy = 3;
            s.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 3;
            s.Counters[(int)HotCounterSlot.BaseHandDraw] = 5;
            s.MaxHandSize = 10;
            s.NextCardUid = 200;
            s.RelicStateCount = (byte)(withPaelsTears ? 1 : 0);
            s.Player = new HotCreature
            {
                CombatId = 1,
                CurrentHp = 10,
                MaxHp = 70,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                SlotIdx = 0,
            };
            s.EnemyCount = 1;
            s.RosterCount = 1;
            s.ActiveEnemyRoster[0] = 0;
            s.Enemies[0] = new HotEnemy
            {
                Vital = new HotCreature
                {
                    CombatId = 10,
                    CurrentHp = 58,
                    MaxHp = 58,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                    SlotIdx = 3,
                },
                MonsterDefId = 1,
                CurrentMoveNode = 0,
                Flags = HotEnemyFlags.Awake,
            };
            ushort uid = 1;
            void AddHandBatch(HotPileKind pile)
            {
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, pile, HotPiles.ZoneCount(in s, pile));
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, pile, HotPiles.ZoneCount(in s, pile));
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 3, CardUid = uid++, BaseEnergyCost = 2, BaseStarCost = -1 }, pile, HotPiles.ZoneCount(in s, pile));
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, pile, HotPiles.ZoneCount(in s, pile));
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, pile, HotPiles.ZoneCount(in s, pile));
            }
            AddHandBatch(HotPileKind.Hand);
            AddHandBatch(HotPileKind.Draw);
            AddHandBatch(HotPileKind.Draw);
            AddHandBatch(HotPileKind.Draw);
            return new HotRootBundle(rules, s, null);
        }

        // Control: spend-all without PaelsTears MUST be unwinnable.
        HotRootBundle noRelicBundle = BuildBundle(withPaelsTears: false);
        HotSearchPolicy noRelicPolicy = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 10, initialPlayerMaxHp: 70, initialEnemyCount: 1, initialLiveDeckCount: 20,
            hasPaelsTears: false, hasIceCream: false, maxDegreeOfParallelism: 1);
        HotPassOutcome noRelicOutcome = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            noRelicBundle, in noRelicPolicy, beamWidth: 64, maxNodes: 20_000, dop: 1, enableTurnBoundaryRollouts: true, out _);
        Check(!noRelicOutcome.HasVictory,
            $"PaelsTears control without relic unexpectedly found a victory (hpLost={noRelicOutcome.BestKey.ProjectedBattleHpLost}).");

        // With PaelsTears: MUST find 0-HP-loss T4 victory at DOP=1 and bit-identical at DOP=8.
        HotRootBundle tearsBundle = BuildBundle(withPaelsTears: true);
        HotSearchPolicy policy1 = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 10, initialPlayerMaxHp: 70, initialEnemyCount: 1, initialLiveDeckCount: 20,
            hasPaelsTears: true, hasIceCream: false, maxDegreeOfParallelism: 1);
        HotSearchPolicy policy8 = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 10, initialPlayerMaxHp: 70, initialEnemyCount: 1, initialLiveDeckCount: 20,
            hasPaelsTears: true, hasIceCream: false, maxDegreeOfParallelism: 8);

        HotPassOutcome out1 = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            tearsBundle, in policy1, beamWidth: 64, maxNodes: 20_000, dop: 1, enableTurnBoundaryRollouts: true, out HotStepTrace trace1);
        HotPassOutcome out8 = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            tearsBundle, in policy8, beamWidth: 64, maxNodes: 20_000, dop: 8, enableTurnBoundaryRollouts: true, out HotStepTrace trace8);

        Check(out1.HasVictory && out1.BestKey.Won && out1.BestKey.ProjectedBattleHpLost == 0 && out1.BestKey.CombatEndedTurn == 4,
            $"PaelsTears 2,4,4,5 failed to find 0-loss T4 win: hasWin={out1.HasVictory}, hpLost={out1.BestKey.ProjectedBattleHpLost}, turn={out1.BestKey.CombatEndedTurn}.");
        Check(out8.HasVictory
            && out1.BestKey == out8.BestKey
            && out1.Stats.ExpandedParents == out8.Stats.ExpandedParents
            && out1.Stats.Transitions == out8.Stats.Transitions
            && trace1.Actions.AsSpan().SequenceEqual(trace8.Actions),
            $"PaelsTears DOP=1 vs DOP=8 diverged: key1={out1.BestKey}, key8={out8.BestKey}, exp=({out1.Stats.ExpandedParents},{out8.Stats.ExpandedParents}).");

        // Replay winning trace to verify T1 ends with 1E -> T2 starts with 5E (PaelsTears 2,4,4,5 verified!).
        CombatHotState replay = tearsBundle.RootState;
        HotColdSidecar? replayCold = null;
        HotExecScratch scratch = new();
        bool saw5EnergyAtT2 = false;
        for (int i = 0; i < trace1.Length; i++)
        {
            HotStepResult stepRes = HotCombatEngine.Step(ref replay, ref replayCold, tearsBundle.Rules, scratch, trace1.Actions[i]);
            Check(stepRes.Executed && !stepRes.NeedsChoice, $"PaelsTears replay failed at step {i}.");
            if (trace1.Actions[i].Kind == HotActionKind.EndTurn && replay.PlayerTurnNumber == 2)
                saw5EnergyAtT2 = replay.Energy == 5;
        }
        Check(saw5EnergyAtT2 && replay.TerminalOutcome == HotCombatOutcome.Victory && replay.Player.CurrentHp == 10,
            $"PaelsTears replay did not trigger 5E at T2 or failed clean win: saw5E={saw5EnergyAtT2}, outcome={replay.TerminalOutcome}, hp={replay.Player.CurrentHp}.");

        // Verify P0 DominatesCandidate & CompareOptionality protection under PaelsTears (turn boundary: 5E vs 3E).
        // All 31 lower-energy nodes have strictly better Score, EnemyHp, PlayableHandCount, and equal OptionalityScore
        // than holdNode, so without preserveEnergy holdNode is dominated and pruned, while with PaelsTears it is retained!
        using HotNodeArena domArena = new();
        using HotBeamRetention domRetention = new();
        Span<int> domCands = stackalloc int[32];
        for (int i = 0; i < 31; i++)
        {
            domCands[i] = domArena.AddNode(new HotSearchNode
            {
                Score = 900_000L - i * 1_000L, Turn = 2, Energy = 3, PlayerHp = 10 + (i / 16), EnemyHp = 52 - (i % 16), AliveEnemyCount = 1,
                OptionalityScore = 6, PlayableHandCount = 4, BoardInvestment = 2,
                Hash = new HotHash128((ulong)(200 + i), 1), StructuralHash = (ulong)(0x2000 + i),
            });
        }
        int holdNode = domArena.AddNode(new HotSearchNode
        {
            Score = 800_000L, Turn = 2, Energy = 5, PlayerHp = 10, EnemyHp = 58, AliveEnemyCount = 1,
            OptionalityScore = 6, PlayableHandCount = 3, BoardInvestment = 2,
            Hash = new HotHash128(102, 1), StructuralHash = 0x1002UL,
        });
        domCands[31] = holdNode;
        Span<int> domOut = stackalloc int[20];
        int domKeptNoRelic = domRetention.PruneLayer(domCands, domArena, 20, domOut, in noRelicPolicy, isTurnBoundary: true, preferPotionBuckets: false, useRolloutScores: false);
        bool keptNoRelic = false;
        for (int i = 0; i < domKeptNoRelic; i++)
            if (domOut[i] == holdNode) keptNoRelic = true;
        int domKeptWithRelic = domRetention.PruneLayer(domCands, domArena, 20, domOut, in policy1, isTurnBoundary: true, preferPotionBuckets: false, useRolloutScores: false);
        bool keptWithRelic = false;
        for (int i = 0; i < domKeptWithRelic; i++)
            if (domOut[i] == holdNode) keptWithRelic = true;
        Check(!keptNoRelic && keptWithRelic,
            $"HotBeamRetention energy protection mismatch: keptNoRelic={keptNoRelic}, keptWithRelic={keptWithRelic}.");
    }

    private static void VerifyIceCreamBank009Whirlwind()
    {
        // Synthetic Test B (Report 5.4.2):
        // Player 40/50 HP, 3 BaseMaxEnergy, IceCream.
        // 2 enemies, 44 HP each: T1-T2 charge (0 incoming), T3 nuke 50 each (100 lethal).
        // T1 hand: [Defend x4, Strike(6)]; T2 draw: [Defend x4, Strike(6)]; T3 draw: [Whirlwind(X,5 AoE), Strike x2, Defend x2].
        // Unique mathematically possible win: bank 0,0,9 energy -> T3 Whirlwind(9) deals 45 AoE double kill -> 0 HP loss!
        HotCardDef[] cards =
        [
            null!,
            MakeEnergyTestCardDef(1, "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, baseCost: 1, baseBlock: 5),
            MakeEnergyTestCardDef(2, "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, baseCost: 1, baseDamage: 6),
            MakeEnergyTestCardDef(3, "WHIRLWIND", CardType.Attack, TargetType.AllEnemies, baseCost: 0, baseDamage: 5, cardId: HotCustomCardId.Whirlwind),
        ];
        HotMonsterMachine machine = new()
        {
            MonsterDefId = 1,
            MonsterEntry = "ICE_CREAM_CHARGER",
            InitialNode = 0,
            Nodes =
            [
                MakeLinearMoveNode(0, "T1_CHARGE", 0, 0, 1),
                MakeLinearMoveNode(1, "T2_CHARGE", 0, 0, 2),
                MakeLinearMoveNode(2, "T3_NUKE", 50, 1, 2),
            ],
            NodeById = new Dictionary<string, short>(StringComparer.Ordinal)
            {
                ["T1_CHARGE"] = 0, ["T2_CHARGE"] = 1, ["T3_NUKE"] = 2,
            },
        };

        HotRootBundle BuildBundle(bool withIceCream)
        {
            HotRelicId[] relics = withIceCream ? [HotRelicId.IceCream] : [];
            HotRules rules = BuildSyntheticEnergyRelicRules(cards, [null!], relics, [machine], enemyCount: 2);
            CombatHotState s = default;
            s.ActiveHookMask = rules.StaticRelicHookMask;
            s.CombatFlags = HotCombatFlags.IsInProgress;
            s.CurrentSide = HotCombatSide.Player;
            s.PlayerPhase = (byte)PlayerTurnPhase.Play;
            s.RoundNumber = 1;
            s.PlayerTurnNumber = 1;
            s.Energy = 3;
            s.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 3;
            s.Counters[(int)HotCounterSlot.BaseHandDraw] = 5;
            s.MaxHandSize = 10;
            s.NextCardUid = 200;
            s.Player = new HotCreature
            {
                CombatId = 1,
                CurrentHp = 40,
                MaxHp = 50,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                SlotIdx = 0,
            };
            s.EnemyCount = 2;
            s.RosterCount = 2;
            for (byte e = 0; e < 2; e++)
            {
                s.ActiveEnemyRoster[e] = e;
                s.Enemies[e] = new HotEnemy
                {
                    Vital = new HotCreature
                    {
                        CombatId = (uint)(10 + e),
                        CurrentHp = 44,
                        MaxHp = 44,
                        Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                        SlotIdx = (byte)(3 + e),
                    },
                    MonsterDefId = 1,
                    CurrentMoveNode = 0,
                    Flags = HotEnemyFlags.Awake,
                };
            }
            ushort uid = 1;
            // T1 Hand: [Defend x4, Strike]
            for (int i = 0; i < 4; i++)
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, s.HandCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, s.HandCount);
            // T2 Draw (top 5): [Defend x4, Strike]
            for (int i = 0; i < 4; i++)
                HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            // T3 Draw (next 5): [Whirlwind(CostsX), Strike x2, Defend x2]
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 3, CardUid = uid++, BaseEnergyCost = 0, BaseStarCost = -1, Flags = HotCardFlags.CostsX }, HotPileKind.Draw, s.DrawCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = uid++, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, s.DrawCount);
            return new HotRootBundle(rules, s, null);
        }

        // Control: without IceCream, T3 has only 3E -> Whirlwind(3)=15 AoE -> unwinnable.
        HotRootBundle noRelicBundle = BuildBundle(withIceCream: false);
        HotSearchPolicy noRelicPolicy = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 40, initialPlayerMaxHp: 50, initialEnemyCount: 2, initialLiveDeckCount: 15,
            hasPaelsTears: false, hasIceCream: false, maxDegreeOfParallelism: 1);
        HotPassOutcome noRelicOutcome = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            noRelicBundle, in noRelicPolicy, beamWidth: 64, maxNodes: 20_000, dop: 1, enableTurnBoundaryRollouts: true, out _);
        Check(!noRelicOutcome.HasVictory,
            $"IceCream control without relic unexpectedly found a victory (hpLost={noRelicOutcome.BestKey.ProjectedBattleHpLost}).");

        // With IceCream: MUST find 0-HP-loss T3 9E Whirlwind double kill at DOP=1 and bit-identical at DOP=8.
        HotRootBundle iceBundle = BuildBundle(withIceCream: true);
        HotSearchPolicy policy1 = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 40, initialPlayerMaxHp: 50, initialEnemyCount: 2, initialLiveDeckCount: 15,
            hasPaelsTears: false, hasIceCream: true, maxDegreeOfParallelism: 1);
        HotSearchPolicy policy8 = new(
            null, default, null, default,
            startTurnNumber: 1, initialPlayerHp: 40, initialPlayerMaxHp: 50, initialEnemyCount: 2, initialLiveDeckCount: 15,
            hasPaelsTears: false, hasIceCream: true, maxDegreeOfParallelism: 8);

        HotPassOutcome out1 = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            iceBundle, in policy1, beamWidth: 64, maxNodes: 20_000, dop: 1, enableTurnBoundaryRollouts: true, out HotStepTrace trace1);
        HotPassOutcome out8 = HotSearchCoordinator.RunSyntheticBeamPassForTest(
            iceBundle, in policy8, beamWidth: 64, maxNodes: 20_000, dop: 8, enableTurnBoundaryRollouts: true, out HotStepTrace trace8);

        Check(out1.HasVictory && out1.BestKey.Won && out1.BestKey.ProjectedBattleHpLost == 0 && out1.BestKey.CombatEndedTurn == 3,
            $"IceCream 0,0,9 Whirlwind failed to find 0-loss T3 win: hasWin={out1.HasVictory}, hpLost={out1.BestKey.ProjectedBattleHpLost}, turn={out1.BestKey.CombatEndedTurn}.");
        Check(out8.HasVictory
            && out1.BestKey == out8.BestKey
            && out1.Stats.ExpandedParents == out8.Stats.ExpandedParents
            && out1.Stats.Transitions == out8.Stats.Transitions
            && trace1.Actions.AsSpan().SequenceEqual(trace8.Actions),
            $"IceCream DOP=1 vs DOP=8 diverged: key1={out1.BestKey}, key8={out8.BestKey}, exp=({out1.Stats.ExpandedParents},{out8.Stats.ExpandedParents}).");

        // Replay winning trace to confirm 0,0,9 energy curve and 9E Whirlwind double kill!
        CombatHotState replay = iceBundle.RootState;
        HotColdSidecar? replayCold = null;
        HotExecScratch scratch = new();
        bool saw6AtT2 = false;
        bool saw9AtT3 = false;
        for (int i = 0; i < trace1.Length; i++)
        {
            HotStepResult stepRes = HotCombatEngine.Step(ref replay, ref replayCold, iceBundle.Rules, scratch, trace1.Actions[i]);
            Check(stepRes.Executed && !stepRes.NeedsChoice, $"IceCream replay failed at step {i}.");
            if (trace1.Actions[i].Kind == HotActionKind.EndTurn)
            {
                if (replay.PlayerTurnNumber == 2) saw6AtT2 = replay.Energy == 6;
                if (replay.PlayerTurnNumber == 3) saw9AtT3 = replay.Energy == 9;
            }
        }
        Check(saw6AtT2 && saw9AtT3 && replay.TerminalOutcome == HotCombatOutcome.Victory && replay.Player.CurrentHp == 40,
            $"IceCream replay did not bank 0,0,9 or failed clean win: saw6={saw6AtT2}, saw9={saw9AtT3}, outcome={replay.TerminalOutcome}, hp={replay.Player.CurrentHp}.");

        // Direct Rollout Pilot B check at T1 boundary (after T1 EndTurn -> T2 with 6E): Pilot B MUST directly promote 0-loss T3 win!
        CombatHotState t2State = iceBundle.RootState;
        HotColdSidecar? t2Cold = null;
        _ = HotCombatEngine.Step(ref t2State, ref t2Cold, iceBundle.Rules, scratch, HotAction.EndTurn());
        Check(t2State.PlayerTurnNumber == 2 && t2State.Energy == 6,
            $"Expected T2 start with 6E, got turn={t2State.PlayerTurnNumber}, E={t2State.Energy}.");
        HotEvalLookup iceLookup = new(iceBundle.Rules);
        using HotNodeArena roArena = new();
        using PackedStateArena roStates = new();
        using HotRolloutEvaluator rollout = new(1);
        int packedLen = HotStatePacker.ComputePackedSize(in t2State);
        int written = HotStatePacker.Pack(ref t2State, ref t2Cold, roStates.Reserve(packedLen), canonicalize: true);
        HotStateHandle hT2 = roStates.CommitReserved(written);
        HotFastSummary t2Sum = HotEvaluator.ExtractStage1(in t2State, in policy1);
        HotEvaluator.EvaluateState(in t2State, t2Cold, iceBundle.Rules, in policy1, in iceLookup, in t2Sum, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures t2Feat);
        int t2NodeId = roArena.AddNode(new HotSearchNode
        {
            ParentId = -1,
            StateHandle = hT2,
            Hash = HotHash.ComputeHash(roStates.GetSpan(hT2), t2Cold),
            Turn = 2,
            ActionCount = 1,
            Score = t2Feat.Score,
            PlayerHp = t2Sum.PlayerHp,
            EnemyHp = t2Sum.EnemyHpSum,
            AliveEnemyCount = t2Sum.AliveEnemyCount,
            Energy = (byte)t2State.Energy,
        });
        Span<int> shortlist = stackalloc int[1] { t2NodeId };
        List<int> roVictories = [];
        HotRolloutStats roStats = default;
        rollout.EvaluateTurnBoundary(shortlist, roArena, roStates, iceBundle.Rules, in policy1, in iceLookup, HotEvalMode.Balanced, horizonTurns: 4, roVictories, ref roStats, CancellationToken.None);
        Check(roVictories.Count > 0 && roStats.RolloutVictoriesFound > 0 && roStats.RolloutVictoriesPromoted > 0,
            $"IceCream Pilot B failed to promote T3 9E Whirlwind victory directly from T2(6E) boundary (victories={roVictories.Count}, found={roStats.RolloutVictoriesFound}, promoted={roStats.RolloutVictoriesPromoted}).");
    }

    private static void VerifyEnergyRelicKernelAndZeroAlloc()
    {
        // Synthetic Test C (Report 5.4.3):
        // 1) IceCream Turn 1 reset (IceCream.cs:16-19) & Turn 2+ carryover + IceCream HookMask == None.
        // 2) PaelsTears + IceCream stacked carryover: E + MaxEnergy + 2.
        // 3) 0-cost card preserves leftover energy (triggers PaelsTears); CostsX drains to 0 (no PaelsTears).
        // 4) ExtraTurnPower triggers PaelsTears +2 energy.
        // 5) HotHash / ComputeStructuralHash / HotTranspositionTable distinguish Energy & PaelsTears state.
        // 6) Zero managed heap allocation (0 B) in HotEvaluator, HotRolloutEvaluator, HotBeamRetention.
        Check(HotRelicCatalog.Get(HotRelicId.IceCream).HookMask == HotHookMask.None,
            $"Expected IceCream HookMask.None, got {HotRelicCatalog.Get(HotRelicId.IceCream).HookMask}.");

        HotCardDef[] cards =
        [
            null!,
            MakeEnergyTestCardDef(1, "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, baseCost: 1, baseDamage: 6),
            MakeEnergyTestCardDef(2, "HEAVY_ATTACK", CardType.Attack, TargetType.AnyEnemy, baseCost: 2, baseDamage: 12),
            MakeEnergyTestCardDef(3, "ZERO_STRIKE", CardType.Attack, TargetType.AnyEnemy, baseCost: 0, baseDamage: 3),
            MakeEnergyTestCardDef(4, "WHIRLWIND", CardType.Attack, TargetType.AllEnemies, baseCost: 0, baseDamage: 5, cardId: HotCustomCardId.Whirlwind),
            MakeEnergyTestCardDef(5, "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, baseCost: 1, baseBlock: 5),
        ];
        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.ExtraTurnPower, HotPowerDomain.Core, "EXTRA_TURN_POWER", PowerType.Buff, HotHookMask.ShouldTakeExtraTurn | HotHookMask.AfterTurnEnd),
        ];
        HotMonsterMachine idleMachine = new()
        {
            MonsterDefId = 1,
            MonsterEntry = "IDLE_DUMMY",
            InitialNode = 0,
            Nodes = [MakeLinearMoveNode(0, "IDLE", 0, 0, 0)],
            NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["IDLE"] = 0 },
        };

        CombatHotState MakeBaseState(HotRules rules, int startEnergy, bool pendingTurnSetup = false)
        {
            CombatHotState s = default;
            s.ActiveHookMask = rules.StaticRelicHookMask;
            s.CombatFlags = HotCombatFlags.IsInProgress | (pendingTurnSetup ? HotCombatFlags.PendingTurnSetup : HotCombatFlags.None);
            s.CurrentSide = HotCombatSide.Player;
            s.PlayerPhase = (byte)(pendingTurnSetup ? PlayerTurnPhase.Start : PlayerTurnPhase.Play);
            s.RoundNumber = 1;
            s.PlayerTurnNumber = 1;
            s.Energy = startEnergy;
            s.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 3;
            s.Counters[(int)HotCounterSlot.BaseHandDraw] = 5;
            s.MaxHandSize = 10;
            s.NextCardUid = 200;
            s.RelicStateCount = (byte)rules.StatefulRelicOrder.Length;
            s.Player = new HotCreature
            {
                CombatId = 1,
                CurrentHp = 70,
                MaxHp = 70,
                Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                SlotIdx = 0,
            };
            s.EnemyCount = 1;
            s.RosterCount = 1;
            s.ActiveEnemyRoster[0] = 0;
            s.Enemies[0] = new HotEnemy
            {
                Vital = new HotCreature
                {
                    CombatId = 10,
                    CurrentHp = 200,
                    MaxHp = 200,
                    Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                    SlotIdx = 3,
                },
                MonsterDefId = 1,
                CurrentMoveNode = 0,
                Flags = HotEnemyFlags.Awake,
            };
            return s;
        }

        HotExecScratch scratch = new();

        // (1) IceCream Turn 1 reset (2 pre-existing -> reset to 3, NOT 5), then Turn 2+ carryover (leave 2 -> 5).
        {
            HotRules iceRules = BuildSyntheticEnergyRelicRules(cards, powers, [HotRelicId.IceCream], [idleMachine], enemyCount: 1);
            CombatHotState s = MakeBaseState(iceRules, startEnergy: 2, pendingTurnSetup: true);
            HotColdSidecar? cold = null;
            HotStepResult setupRes = HotCombatEngine.Step(ref s, ref cold, iceRules, scratch, HotAction.TurnSetup());
            Check(setupRes.Executed && s.PlayerTurnNumber == 1 && s.Energy == 3,
                $"IceCream Turn 1 must reset Energy to 3 (not accumulate), got turn={s.PlayerTurnNumber}, E={s.Energy}.");
            s.Energy = 2;
            HotStepResult endRes = HotCombatEngine.Step(ref s, ref cold, iceRules, scratch, HotAction.EndTurn());
            Check(endRes.Executed && s.PlayerTurnNumber == 2 && s.Energy == 5,
                $"IceCream Turn 2 carryover expected E=5 (2+3), got turn={s.PlayerTurnNumber}, E={s.Energy}.");
        }

        // (2) PaelsTears + IceCream stacked carryover: E(2) + MaxEnergy(3) + PaelsTears(2) = 7.
        HotRules bothRules = BuildSyntheticEnergyRelicRules(cards, powers, [HotRelicId.PaelsTears, HotRelicId.IceCream], [idleMachine], enemyCount: 1);
        byte paelsSlot = bothRules.GetRelicStateSlot(HotRelicId.PaelsTears);
        {
            CombatHotState s = MakeBaseState(bothRules, startEnergy: 2);
            HotColdSidecar? cold = null;
            HotStepResult res = HotCombatEngine.Step(ref s, ref cold, bothRules, scratch, HotAction.EndTurn());
            Check(res.Executed && s.PlayerTurnNumber == 2 && s.Energy == 7 && s.RelicStates[paelsSlot].Current == 1,
                $"PaelsTears + IceCream stacked carryover expected E=7 (2+3+2), got turn={s.PlayerTurnNumber}, E={s.Energy}, flag={s.RelicStates[paelsSlot].Current}.");
        }

        // (3) 0-cost card preserves leftover energy (triggers PaelsTears -> 5E); CostsX drains to 0 (no PaelsTears -> 3E).
        HotRules tearsRules = BuildSyntheticEnergyRelicRules(cards, powers, [HotRelicId.PaelsTears], [idleMachine], enemyCount: 1);
        byte tearsOnlySlot = tearsRules.GetRelicStateSlot(HotRelicId.PaelsTears);
        {
            CombatHotState s = MakeBaseState(tearsRules, startEnergy: 3);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = 1, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Hand, 0);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 3, CardUid = 2, BaseEnergyCost = 0, BaseStarCost = -1 }, HotPileKind.Hand, 1);
            HotColdSidecar? cold = null;
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0)); // 3->1
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, new HotAction(HotActionKind.PlayCard, 0, 0)); // 0-cost, stays 1
            Check(s.Energy == 1, $"Expected 1E after 2-cost + 0-cost, got {s.Energy}.");
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, HotAction.EndTurn());
            Check(s.PlayerTurnNumber == 2 && s.Energy == 5 && s.RelicStates[tearsOnlySlot].Current == 1,
                $"0-cost card should preserve PaelsTears (+2 -> 5E), got E={s.Energy}, flag={s.RelicStates[tearsOnlySlot].Current}.");
        }
        {
            CombatHotState s = MakeBaseState(tearsRules, startEnergy: 3);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 4, CardUid = 1, BaseEnergyCost = 0, BaseStarCost = -1, Flags = HotCardFlags.CostsX }, HotPileKind.Hand, 0);
            HotColdSidecar? cold = null;
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1)); // Whirlwind(3) -> 0E
            Check(s.Energy == 0 && s.Enemies[0].Vital.CurrentHp == 185,
                $"Whirlwind(3) expected E=0 & enemy HP=185, got E={s.Energy}, hp={s.Enemies[0].Vital.CurrentHp}.");
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, HotAction.EndTurn());
            Check(s.PlayerTurnNumber == 2 && s.Energy == 3 && s.RelicStates[tearsOnlySlot].Current == 0,
                $"CostsX drain to 0E must NOT trigger PaelsTears, got E={s.Energy}, flag={s.RelicStates[tearsOnlySlot].Current}.");
        }

        // (4) ExtraTurnPower triggers PaelsTears +2 energy without advancing RoundNumber.
        {
            CombatHotState s = MakeBaseState(tearsRules, startEnergy: 1);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, tearsRules, scratch, 0, 0, HotPowerId.ExtraTurnPower, 1);
            _ = HotCombatEngine.Step(ref s, ref cold, tearsRules, scratch, HotAction.EndTurn());
            Check(s.PlayerTurnNumber == 2 && s.RoundNumber == 1 && s.Energy == 5,
                $"ExtraTurnPower + PaelsTears expected turn=2, round=1, E=5, got turn={s.PlayerTurnNumber}, round={s.RoundNumber}, E={s.Energy}.");
        }

        // (5) HotHash / ComputeStructuralHash / HotTranspositionTable distinguish Energy and PaelsTears slot.
        {
            using PackedStateArena hashStates = new();
            using HotTranspositionTable hashTt = new();
            CombatHotState sA = MakeBaseState(bothRules, startEnergy: 1);
            CombatHotState sB = MakeBaseState(bothRules, startEnergy: 0);
            CombatHotState sC = MakeBaseState(bothRules, startEnergy: 1);
            sC.RelicStates[paelsSlot].Current = 1;

            HotColdSidecar? cA = null, cB = null, cC = null;
            int lA = HotStatePacker.Pack(ref sA, ref cA, hashStates.Reserve(HotStatePacker.ComputePackedSize(in sA)), canonicalize: true);
            HotStateHandle hA = hashStates.CommitReserved(lA);
            int lB = HotStatePacker.Pack(ref sB, ref cB, hashStates.Reserve(HotStatePacker.ComputePackedSize(in sB)), canonicalize: true);
            HotStateHandle hB = hashStates.CommitReserved(lB);
            int lC = HotStatePacker.Pack(ref sC, ref cC, hashStates.Reserve(HotStatePacker.ComputePackedSize(in sC)), canonicalize: true);
            HotStateHandle hC = hashStates.CommitReserved(lC);

            HotHash128 hhA = HotHash.ComputeHash(hashStates.GetSpan(hA), cA);
            HotHash128 hhB = HotHash.ComputeHash(hashStates.GetSpan(hB), cB);
            HotHash128 hhC = HotHash.ComputeHash(hashStates.GetSpan(hC), cC);
            ulong shA = HotHash.ComputeStructuralHash(hashStates.GetSpan(hA), cA);
            ulong shB = HotHash.ComputeStructuralHash(hashStates.GetSpan(hB), cB);
            ulong shC = HotHash.ComputeStructuralHash(hashStates.GetSpan(hC), cC);
            Check(hhA != hhB && hhA != hhC && shA != shB && shA != shC,
                "HotHash / StructuralHash failed to distinguish Energy or PaelsTears state.");

            HotTtQuality q = new(100, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 10);
            HotTtProbeData pA = new(hhA, q);
            HotTtProbeData pB = new(hhB, q);
            HotTtProbeData pC = new(hhC, q);
            hashTt.InsertAdmitted(in pA, hA, cA, hashStates, -1);
            Check(hashTt.CheckDominance(in pB, hashStates.GetSpan(hB), cB, hashStates, out _) == HotTtResult.Admitted
                && hashTt.CheckDominance(in pC, hashStates.GetSpan(hC), cC, hashStates, out _) == HotTtResult.Admitted,
                "HotTranspositionTable falsely collapsed states with distinct Energy or PaelsTears state.");
        }

        // (6) Zero managed heap allocation (0 B) for Evaluator, Rollout, and BeamRetention under PaelsTears + IceCream.
        {
            HotSearchPolicy bothPolicy = new(
                null, default, null, default,
                startTurnNumber: 1, initialPlayerHp: 70, initialPlayerMaxHp: 70, initialEnemyCount: 1, initialLiveDeckCount: 5,
                hasPaelsTears: true, hasIceCream: true, maxDegreeOfParallelism: 1);
            HotEvalLookup bothLookup = new(bothRules);
            CombatHotState s = MakeBaseState(bothRules, startEnergy: 4);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 1, CardUid = 1, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 0);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 4, CardUid = 2, BaseEnergyCost = 0, BaseStarCost = -1, Flags = HotCardFlags.CostsX }, HotPileKind.Hand, 1);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 5, CardUid = 3, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Hand, 2);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 2, CardUid = 4, BaseEnergyCost = 2, BaseStarCost = -1 }, HotPileKind.Draw, 0);
            HotPiles.AddCard(ref s, new HotCard { CardDefId = 5, CardUid = 5, BaseEnergyCost = 1, BaseStarCost = -1 }, HotPileKind.Draw, 1);

            // Warmup & measure HotEvaluator.EvaluateState (0 B)
            HotFastSummary sum = HotEvaluator.ExtractStage1(in s, in bothPolicy);
            HotEvaluator.EvaluateState(in s, null, bothRules, in bothPolicy, in bothLookup, in sum, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures featWarm, computeStructSigs: true);
            long evalBefore = GC.GetAllocatedBytesForCurrentThread();
            HotEvaluator.EvaluateState(in s, null, bothRules, in bothPolicy, in bothLookup, in sum, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures featCheck, computeStructSigs: true);
            long evalAlloc = GC.GetAllocatedBytesForCurrentThread() - evalBefore;
            Check(evalAlloc == 0 && featCheck.Score == featWarm.Score && featCheck.BoardInvestment == featWarm.BoardInvestment && featCheck.OptionalityScore == featWarm.OptionalityScore,
                $"HotEvaluator allocated {evalAlloc} B or diverged under PaelsTears+IceCream.");

            // Warmup & measure HotRolloutEvaluator.EvaluateTurnBoundary (0 B)
            using HotNodeArena roArena = new();
            using PackedStateArena roStates = new();
            using HotRolloutEvaluator rollout = new(1);
            HotColdSidecar? sCold = null;
            int plen = HotStatePacker.Pack(ref s, ref sCold, roStates.Reserve(HotStatePacker.ComputePackedSize(in s)), canonicalize: true);
            HotStateHandle sh = roStates.CommitReserved(plen);
            int nid1 = roArena.AddNode(new HotSearchNode { ParentId = -1, StateHandle = sh, Hash = HotHash.ComputeHash(roStates.GetSpan(sh), null), Turn = 1, PlayerHp = 70, EnemyHp = 200, AliveEnemyCount = 1, Energy = 4 });
            int nid2 = roArena.AddNode(new HotSearchNode { ParentId = -1, StateHandle = sh, Hash = new HotHash128(9999, 1), Turn = 1, PlayerHp = 70, EnemyHp = 200, AliveEnemyCount = 1, Energy = 4 });
            List<int> roWins = new(4);
            HotRolloutStats roStats = default;
            Span<int> warmIds = stackalloc int[1] { nid1 };
            rollout.EvaluateTurnBoundary(warmIds, roArena, roStates, bothRules, in bothPolicy, in bothLookup, HotEvalMode.Balanced, horizonTurns: 2, roWins, ref roStats, CancellationToken.None);
            roWins.Clear();
            Span<int> measIds = stackalloc int[1] { nid2 };
            long roBefore = GC.GetAllocatedBytesForCurrentThread();
            rollout.EvaluateTurnBoundary(measIds, roArena, roStates, bothRules, in bothPolicy, in bothLookup, HotEvalMode.Balanced, horizonTurns: 2, roWins, ref roStats, CancellationToken.None);
            long roAlloc = GC.GetAllocatedBytesForCurrentThread() - roBefore;
            Check(roAlloc == 0, $"HotRolloutEvaluator allocated {roAlloc} managed bytes under PaelsTears+IceCream.");

            // Warmup & measure HotBeamRetention.PruneLayer with preserveEnergy=true (0 B)
            using HotNodeArena retArena = new();
            using HotBeamRetention retention = new(64);
            Span<int> retIn = stackalloc int[16];
            for (int i = 0; i < 16; i++)
            {
                retIn[i] = retArena.AddNode(new HotSearchNode
                {
                    Hash = new HotHash128((ulong)(500 + i), 1),
                    Score = 500_000L - i * 1_000L,
                    Turn = 2,
                    PlayerHp = 70,
                    EnemyHp = 180 + i,
                    AliveEnemyCount = 1,
                    Energy = (byte)(i % 10),
                    OptionalityScore = (byte)(3 + (i % 6)),
                    BoardInvestment = (byte)(2 + (i % 4)),
                });
            }
            Span<int> retOut = stackalloc int[8];
            retention.PrepareMember(16, 8);
            _ = retention.PruneLayer(retIn, retArena, 8, retOut, in bothPolicy, isTurnBoundary: true, preferPotionBuckets: false, useRolloutScores: false);
            long retBefore = GC.GetAllocatedBytesForCurrentThread();
            int retKept = retention.PruneLayer(retIn, retArena, 8, retOut, in bothPolicy, isTurnBoundary: true, preferPotionBuckets: false, useRolloutScores: false);
            long retAlloc = GC.GetAllocatedBytesForCurrentThread() - retBefore;
            Check(retAlloc == 0 && retKept == 8, $"HotBeamRetention allocated {retAlloc} B (kept={retKept}) under PaelsTears+IceCream.");
        }
    }

    private static void VerifyTurnSetupStratifiedRetention()
    {
        using HotNodeArena arena = new();
        using HotBeamRetention retention = new();

        int rootId = arena.AddNode(new HotSearchNode { ParentId = -1, Score = 0, Turn = 1, PlayerHp = 60, EnemyHp = 100, Hash = new HotHash128(1000, 0) });
        int groupSloth = arena.AddNode(new HotSearchNode { ParentId = rootId, Score = -1_152_000L, Turn = 1, PlayerHp = 60, EnemyHp = 100, Hash = new HotHash128(1001, 0) });
        int groupAmnesia = arena.AddNode(new HotSearchNode { ParentId = rootId, Score = -216_000L, Turn = 1, PlayerHp = 60, EnemyHp = 100, Hash = new HotHash128(1002, 0) });

        // Build 2-hop descendants under each TurnSetup branch with strong constant static skew (-1,152,000 vs 0).
        int[] candidates = new int[24];
        int slothParent = arena.AddNode(new HotSearchNode { ParentId = groupSloth, Score = -1_100_000L, Turn = 1, PlayerHp = 58, EnemyHp = 90, Hash = new HotHash128(1010, 0) });
        int amnesiaParent = arena.AddNode(new HotSearchNode { ParentId = groupAmnesia, Score = 10_000L, Turn = 1, PlayerHp = 58, EnemyHp = 90, Hash = new HotHash128(1020, 0) });
        for (int i = 0; i < 12; i++)
        {
            candidates[i] = arena.AddNode(new HotSearchNode
            {
                ParentId = slothParent,
                Score = -1_150_000L + (12 - i) * 1000L,
                Turn = 2,
                PlayerHp = 55 - (i % 4),
                EnemyHp = 80 - i * 2,
                Hash = new HotHash128((ulong)(2000 + i), 0),
                StructuralHash = (ulong)(0xA000 + i),
            });
            candidates[12 + i] = arena.AddNode(new HotSearchNode
            {
                ParentId = amnesiaParent,
                Score = 50_000L + (12 - i) * 1000L,
                Turn = 2,
                PlayerHp = 55 - (i % 4),
                EnemyHp = 80 - i * 2,
                Hash = new HotHash128((ulong)(3000 + i), 0),
                StructuralHash = (ulong)(0xB000 + i),
            });
        }

        Span<int> outBuf = stackalloc int[10];
        Span<int> outBuf2 = stackalloc int[10];
        retention.PrepareMember(24, 10);

        // Without TurnSetup stratification, the heavily skewed Sloth branch gets 0/10 seats.
        int keptUnprotected = retention.PruneLayer(candidates, arena, beamWidth: 10, outBuf, isTurnBoundary: true, turnLayer: 2);
        int unprotectedSlothCount = 0;
        for (int i = 0; i < keptUnprotected; i++)
        {
            if (arena.GetRef(outBuf[i]).ParentId == slothParent)
                unprotectedSlothCount++;
        }
        Check(keptUnprotected == 10 && unprotectedSlothCount == 0,
            $"Expected unprotected skewed branch to get 0/10 seats, got {unprotectedSlothCount}/{keptUnprotected}.");

        // With TurnSetup stratification (maxProtectedTurnLayer=3), both branches retain >= 40% floor through turnLayer <= 3.
        ReadOnlySpan<int> groups = [groupSloth, groupAmnesia];
        retention.SetTurnSetupGroups(rootId, groups, maxProtectedTurnLayer: 3);
        int keptProtected = retention.PruneLayer(candidates, arena, beamWidth: 10, outBuf, isTurnBoundary: true, turnLayer: 2);
        int protectedSlothCount = 0;
        int protectedAmnesiaCount = 0;
        for (int i = 0; i < keptProtected; i++)
        {
            int pid = arena.GetRef(outBuf[i]).ParentId;
            if (pid == slothParent) protectedSlothCount++;
            else if (pid == amnesiaParent) protectedAmnesiaCount++;
        }
        Check(keptProtected == 10 && protectedSlothCount >= 4 && protectedAmnesiaCount >= 4,
            $"TurnSetup stratification failed to preserve both branches: sloth={protectedSlothCount}, amnesia={protectedAmnesiaCount}.");

        // Determinism + 0 B steady-state allocation check.
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int keptRepeat = retention.PruneLayer(candidates, arena, beamWidth: 10, outBuf2, isTurnBoundary: true, turnLayer: 2);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Check(keptRepeat == keptProtected && outBuf[..keptProtected].SequenceEqual(outBuf2[..keptRepeat]),
            "TurnSetup stratified pruning was not deterministic.");
        Check(allocDelta == 0,
            $"TurnSetup stratified pruning allocated {allocDelta} B in steady state (expected 0 B).");

        // Beyond maxProtectedTurnLayer (turnLayer=4), stratification cleanly hands back to merit pruning.
        int keptLate = retention.PruneLayer(candidates, arena, beamWidth: 10, outBuf, isTurnBoundary: true, turnLayer: 4);
        int lateSlothCount = 0;
        for (int i = 0; i < keptLate; i++)
        {
            if (arena.GetRef(outBuf[i]).ParentId == slothParent)
                lateSlothCount++;
        }
        Check(keptLate == 10 && lateSlothCount == 0,
            $"TurnSetup stratification did not release past maxProtectedTurnLayer: lateSloth={lateSlothCount}.");

        // ClearTurnSetupGroups restores standard pruning immediately.
        retention.ClearTurnSetupGroups();
        int keptCleared = retention.PruneLayer(candidates, arena, beamWidth: 10, outBuf, isTurnBoundary: true, turnLayer: 1);
        int clearedSlothCount = 0;
        for (int i = 0; i < keptCleared; i++)
        {
            if (arena.GetRef(outBuf[i]).ParentId == slothParent)
                clearedSlothCount++;
        }
        Check(keptCleared == 10 && clearedSlothCount == 0,
            $"ClearTurnSetupGroups did not deactivate stratification: clearedSloth={clearedSlothCount}.");
    }


    public static int RunParityChecks(string[] args)
    {
        bool runA = true, runB1 = true, runB2 = true, runC = true;
        int parallelDop = 8;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--dop" && i + 1 < args.Length)
            {
                parallelDop = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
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
        parallelDop = Math.Clamp(parallelDop, 1,
            Math.Min(Environment.ProcessorCount, HotSearchConstants.MaximumSearchMaxDegreeOfParallelism));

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
                Console.WriteLine($"=== Gate B2: HotSearch DOP=1 vs DOP={parallelDop} Determinism (dev-00 & dev-01) ===");
                failures += RunGateB2Determinism(repoRoot, outDir, loop, parallelDop);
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

    private static int RunGateB2Determinism(string repoRoot, string outDir, MainLoopContext loop, int parallelDop)
    {
        if (parallelDop <= 1)
        {
            Console.WriteLine($"[FAIL] Gate B2 requires effective parallelDop > 1 (got {parallelDop}; pass --dop >= 2 on a multi-core host).");
            return 1;
        }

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
                    BudgetOverrideMilliseconds = 600_000,
                    EnableAnytimePortfolio = false,
                };

                foreach (bool coordinator in new[] { false, true })
                {
                    string mode = coordinator ? "Coordinator" : "Evaluate";
                    SearchPolicySnapshot p1 = basePolicy with { MaxDegreeOfParallelism = 1 };
                    SearchPolicySnapshot parallelPolicy = basePolicy with { MaxDegreeOfParallelism = parallelDop };
                    SolverResult r1 = coordinator
                        ? HotSearchCoordinator.Solve(root, names, damage, p1, CancellationToken.None, null)
                        : HotSearchCoordinator.SolveSingleBeam(root, names, damage, p1, CancellationToken.None);
                    SolverResult parallel = coordinator
                        ? HotSearchCoordinator.Solve(root, names, damage, parallelPolicy, CancellationToken.None, null)
                        : HotSearchCoordinator.SolveSingleBeam(root, names, damage, parallelPolicy, CancellationToken.None);

                    bool exact = RouteSignature(r1) == RouteSignature(parallel)
                        && r1.Continuations.SequenceEqual(parallel.Continuations)
                        && r1.ExactTerminalRouteKey == parallel.ExactTerminalRouteKey
                        && r1.TotalExpandedNodes == parallel.TotalExpandedNodes
                        && r1.TotalTransitionCount == parallel.TotalTransitionCount
                        && r1.TotalChoiceBranchesEvaluated == parallel.TotalChoiceBranchesEvaluated
                        && r1.StopReason == parallel.StopReason
                        && r1.ProjectedBattleHpLost == parallel.ProjectedBattleHpLost
                        && r1.PotionCount == parallel.PotionCount
                        && r1.BestNode.Score == parallel.BestNode.Score;
                    if (!exact)
                    {
                        Console.WriteLine(
                            $"[FAIL] Gate B2 {label} ({mode}): DOP=1 vs DOP={parallelDop} diverged: " +
                            $"dop1=(hp={r1.ProjectedBattleHpLost},pot={r1.PotionCount},nodes={r1.TotalExpandedNodes},stop={r1.StopReason}) " +
                            $"dop{parallelDop}=(hp={parallel.ProjectedBattleHpLost},pot={parallel.PotionCount},nodes={parallel.TotalExpandedNodes},stop={parallel.StopReason})");
                        failures++;
                    }
                    else
                    {
                        Console.WriteLine(
                            $"[PASS] Gate B2 {label} ({mode}): DOP=1 == DOP={parallelDop} exact " +
                            $"(hpLost={r1.ProjectedBattleHpLost}, pot={r1.PotionCount}, actions={r1.BestNode.Actions.Count}, score={r1.BestNode.Score:F0})");
                    }
                }

                if (label == "dev-00-ironclad-elite")
                    VerifyStagedRelocation(root, damage, basePolicy);

                if (label == "dev-01-silent-elite")
                {
                    // Regression test for parent-tail buffer sizing: at W=96, earlyTurnBoundaryWidth (144) > maxMidTurnWidth (120).
                    // Tight MaxExpandedNodes quotas force wave-0 truncation on a wide turn boundary so tail.Length can exceed 120.
                    foreach (int tightNodes in new[] { 180, 260, 420 })
                    {
                        SearchPolicySnapshot tailPolicy = basePolicy with
                        {
                            Profile = new SolverSearchProfile(96, tightNodes, 32, 18, 24, 60_000),
                            MaxDegreeOfParallelism = parallelDop,
                        };
                        _ = HotSearchCoordinator.SolveSingleBeam(root, names, damage, tailPolicy, CancellationToken.None);
                    }

                    bool sawWidened1 = false;
                    List<string> referenceMembers = [];
                    static void CaptureMember(List<string> members, string line)
                    {
                        if (line.StartsWith("[HotSearchMember]", StringComparison.Ordinal))
                            members.Add(line[..line.IndexOf(" peakRssBytes=", StringComparison.Ordinal)]);
                    }
                    SearchPolicySnapshot stage4Base = basePolicy with
                    {
                        EnableAnytimePortfolio = true,
                        BudgetOverrideMilliseconds = 600_000,
                        PortfolioMaxTotalExpandedNodes = 500_000,
                        MeasurePhasePerformance = true,
                    };
                    SearchPolicySnapshot s4p1 = stage4Base with
                    {
                        MaxDegreeOfParallelism = 1,
                        Diagnostics = new SearchDiagnosticsSink(
                            line => { if (line.Contains("stage=4 ") && line.Contains("width=960 ")) sawWidened1 = true; },
                            _ => { }),
                    };
                    SearchPolicySnapshot s4pN = stage4Base with
                    {
                        MaxDegreeOfParallelism = parallelDop,
                        Diagnostics = new SearchDiagnosticsSink(
                            line => CaptureMember(referenceMembers, line),
                            _ => { }),
                    };
                    SolverResult r1 = HotSearchCoordinator.Solve(root, names, damage, s4p1, CancellationToken.None, null);
                    SolverResult parallel = HotSearchCoordinator.Solve(root, names, damage, s4pN, CancellationToken.None, null);
                    bool sawWidenedParallel = referenceMembers.Any(line => line.Contains("stage=4 ") && line.Contains("width=960 "));
                    foreach (int seconds in new[] { 15, 30, 60, 180 })
                    {
                        List<string> members = [];
                        SearchPolicySnapshot shorter = s4pN with
                        {
                            BudgetOverrideMilliseconds = seconds * 1000,
                            Diagnostics = new SearchDiagnosticsSink(line => CaptureMember(members, line), _ => { }),
                        };
                        SolverResult result = HotSearchCoordinator.Solve(root, names, damage, shorter, CancellationToken.None, null);
                        Check(members.Count > 0 && members.Count <= referenceMembers.Count, $"Unexpected member count at {seconds}s.");
                        for (int i = 0; i < members.Count; i++)
                        {
                            string actual = members[i];
                            string expected = referenceMembers[i];
                            bool memberTimedOut = actual.Contains(" stop=TimeLimit ", StringComparison.Ordinal);
                            if (i == members.Count - 1 && memberTimedOut)
                            {
                                Check(result.StopReason == SearchStopReason.TimeLimit,
                                    $"{seconds}s last member hit TimeLimit but aggregate stop was {result.StopReason}.");
                                actual = actual[..actual.IndexOf(" stop=", StringComparison.Ordinal)];
                                expected = expected[..expected.IndexOf(" stop=", StringComparison.Ordinal)];
                            }
                            Check(actual == expected, $"{seconds}s member {i} diverged from the 600s prefix: {actual} / {expected}");
                        }
                        Check(result.StopReason == SearchStopReason.TimeLimit || members.Count == referenceMembers.Count,
                            $"{seconds}s left work before the common W960 fixed-work endpoint.");
                        Console.WriteLine($"[PASS] {seconds}s / 600s portfolio prefix: {members.Count} members, stop={result.StopReason}.");
                    }

                    bool exact = r1.EscalationStage == 4
                        && parallel.EscalationStage == 4
                        && sawWidened1
                        && sawWidenedParallel
                        && r1.StopReason == SearchStopReason.ConfiguredPassesCompleted
                        && RouteSignature(r1) == RouteSignature(parallel)
                        && r1.Continuations.SequenceEqual(parallel.Continuations)
                        && r1.ExactTerminalRouteKey == parallel.ExactTerminalRouteKey
                        && r1.TotalExpandedNodes == parallel.TotalExpandedNodes
                        && r1.TotalTransitionCount == parallel.TotalTransitionCount
                        && r1.TotalChoiceBranchesEvaluated == parallel.TotalChoiceBranchesEvaluated
                        && r1.StopReason == parallel.StopReason
                        && r1.ProjectedBattleHpLost == parallel.ProjectedBattleHpLost
                        && r1.PotionCount == parallel.PotionCount
                        && r1.BestNode.Score == parallel.BestNode.Score;
                    if (!exact)
                    {
                        Console.WriteLine(
                            $"[FAIL] Gate B2 {label} (CoordinatorStage4): DOP=1 vs DOP={parallelDop} diverged or missed Stage4/W960: " +
                            $"dop1=(stage={r1.EscalationStage},w960={sawWidened1},hp={r1.ProjectedBattleHpLost},pot={r1.PotionCount},nodes={r1.TotalExpandedNodes},stop={r1.StopReason}) " +
                            $"dop{parallelDop}=(stage={parallel.EscalationStage},w960={sawWidenedParallel},hp={parallel.ProjectedBattleHpLost},pot={parallel.PotionCount},nodes={parallel.TotalExpandedNodes},stop={parallel.StopReason})");
                        failures++;
                    }
                    else
                    {
                        Console.WriteLine(
                            $"[PASS] Gate B2 {label} (CoordinatorStage4): DOP=1 == DOP={parallelDop} exact " +
                            $"(stage=4, w960=True, hpLost={r1.ProjectedBattleHpLost}, pot={r1.PotionCount}, nodes={r1.TotalExpandedNodes}, stop={r1.StopReason})");
                    }

                    failures += VerifySuffixLnsGate(label, root, names, damage, basePolicy, parallelDop);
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

    private static int VerifySuffixLnsGate(
        string label,
        CombatRootSnapshot root,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot basePolicy,
        int parallelDop)
    {
        int failures = 0;

        // 1. Economic baseline parity with non-zero prior BattleDamageSnapshot + DOP=1 == DOP=N suffix pass
        BattleDamageSnapshot priorDamage = new(
            HpLostSoFar: damage.HpLostSoFar + 7,
            SoldHpCommitted: damage.SoldHpCommitted,
            PotionsUsedSoFar: damage.PotionsUsedSoFar + 1,
            PotionIdsUsedSoFar: damage.PotionIdsUsedSoFar.Concat(["BLOCK_POTION"]).ToArray(),
            HpRecoveredOrGainedSoFar: damage.HpRecoveredOrGainedSoFar + 2);

        SearchPolicySnapshot singleP1 = basePolicy with { MaxDegreeOfParallelism = 1 };
        SearchPolicySnapshot singlePN = basePolicy with { MaxDegreeOfParallelism = parallelDop };

        _ = HotSearchCoordinator.SolveSingleBeamWithTrace(root, names, priorDamage, singleP1, out HotStepTrace baseTrace, out _);

        HotRootBundle rootBundle = root.HotRoot;
        CombatHotState rootState = rootBundle.RootState;
        short[] rootCosts = HotPotionPolicy.BuildRootSlotCosts(root, in rootState, rootBundle.Rules, singleP1.PotionStrategy.Thresholds);
        HotSearchPolicy hotPolicy = new(root, priorDamage, singleP1, rootBundle.Rules, in rootState, rootCosts);
        HotEvalLookup evalLookup = new(rootBundle.Rules);

        Span<int> boundaries = stackalloc int[HotSuffixLns.MaxExtractedBoundaries];
        int boundaryCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(rootBundle, in hotPolicy, rootCosts, in baseTrace, boundaries);
        if (boundaryCount < 1)
        {
            Console.WriteLine($"[FAIL] Gate B2 {label} (SuffixLNS): expected >= 1 clean turn boundary from multi-turn trace, got {boundaryCount}.");
            return 1;
        }

        // Verify mid-turn truncation is safely rejected (never re-roots mid-turn)
        int midTurnLen = boundaries[0] - 1;
        if (midTurnLen > 0)
        {
            HotStepTrace midOnly = new(baseTrace.Actions[..midTurnLen], baseTrace.Choices[..midTurnLen], firstTurnBoundaryStepCount: 0);
            Span<int> midBounds = stackalloc int[4];
            int midBoundCount = HotSuffixLns.CollectCleanTurnBoundaryStepCounts(rootBundle, in hotPolicy, rootCosts, in midOnly, midBounds);
            bool midAccepted = HotSuffixLns.TryReplayPrefixCheckpoint(rootBundle, in hotPolicy, rootCosts, in baseTrace, midTurnLen, 1, out _);
            if (midBoundCount != 0 || midAccepted)
            {
                Console.WriteLine($"[FAIL] Gate B2 {label} (SuffixLNS MidTurnSafety): mid-turn prefix was not rejected (bounds={midBoundCount}, accepted={midAccepted}).");
                failures++;
            }
        }

        bool ok1 = HotSearchCoordinator.TrySolveSuffixFromPrefixForTest(
            root, names, priorDamage, singleP1, in baseTrace, boundaries[0], allowAdditionalPaidPotions: true,
            out HotSuffixCheckpointSeed seed1, out HotRouteKey suffixKey1, out HotRouteKey verifiedKey1,
            out HotStepTrace joined1, out SolverResult? mat1);
        bool okN = HotSearchCoordinator.TrySolveSuffixFromPrefixForTest(
            root, names, priorDamage, singlePN, in baseTrace, boundaries[0], allowAdditionalPaidPotions: true,
            out HotSuffixCheckpointSeed seedN, out HotRouteKey suffixKeyN, out HotRouteKey verifiedKeyN,
            out HotStepTrace joinedN, out SolverResult? matN);

        bool economicParity = ok1 && okN
            && mat1 != null && matN != null
            && seed1.StateHash == seedN.StateHash
            && seed1.CheckpointTurn == root.StartTurnNumber + 1
            && seed1.ActionsThisTurn == 0
            && seed1.ActionCount == boundaries[0]
            && verifiedKey1.NetPersistentHpDeltaCenti == suffixKey1.NetPersistentHpDeltaCenti
            && verifiedKey1.NetPotionOpportunityCostCenti == suffixKey1.NetPotionOpportunityCostCenti
            && verifiedKey1.ProjectedBattleHpLost == suffixKey1.ProjectedBattleHpLost
            && verifiedKey1.ProjectedBattlePotionCount == suffixKey1.ProjectedBattlePotionCount
            && verifiedKey1.PotionMask == suffixKey1.PotionMask
            && mat1.BattleHpLostSoFar == priorDamage.HpLostSoFar
            && mat1.BattlePotionsUsedSoFar == priorDamage.PotionsUsedSoFar
            && mat1.StartTurnNumber == root.StartTurnNumber
            && mat1.ProjectedBattleHpLost == verifiedKey1.ProjectedBattleHpLost
            && verifiedKey1 == verifiedKeyN
            && joined1.Length == joinedN.Length
            && RouteSignature(mat1) == RouteSignature(matN)
            && mat1.Continuations.SequenceEqual(matN.Continuations)
            && mat1.ExactTerminalRouteKey == matN.ExactTerminalRouteKey;
        if (!economicParity)
        {
            Console.WriteLine(
                $"[FAIL] Gate B2 {label} (SuffixLNS EconomicParity): ok=({ok1},{okN}), cpTurn={seed1.CheckpointTurn}, " +
                $"vKey1=({verifiedKey1.NetPersistentHpDeltaCenti},{verifiedKey1.NetPotionOpportunityCostCenti},{verifiedKey1.ProjectedBattleHpLost}), " +
                $"sKey1=({suffixKey1.NetPersistentHpDeltaCenti},{suffixKey1.NetPotionOpportunityCostCenti},{suffixKey1.ProjectedBattleHpLost})");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[PASS] Gate B2 {label} (SuffixLNS EconomicParity+DOP): exact T0 economic baseline & DOP=1==DOP={parallelDop} " +
                $"(cpTurn={seed1.CheckpointTurn}, priorHp={priorDamage.HpLostSoFar}, projHp={mat1!.ProjectedBattleHpLost}, potMask=0x{verifiedKey1.PotionMask:X})");
        }

        // 2. Full T0 replay verification negative gates (tampered economic key + illegal action rejection)
        if (ok1 && !joined1.IsEmpty)
        {
            HotRouteKey tamperedKey = suffixKey1 with { NetPersistentHpDeltaCenti = suffixKey1.NetPersistentHpDeltaCenti + 500 };
            bool acceptedTampered = HotSuffixLns.TryVerifyJoinedRouteFromRoot(
                rootBundle, in hotPolicy, in evalLookup, rootCosts, in joined1, HotEvalMode.Balanced, in tamperedKey, out _);

            HotAction[] illegalActions = (HotAction[])joined1.Actions.Clone();
            illegalActions[^1] = new HotAction(HotActionKind.PlayCard, 120, -1);
            HotStepTrace illegalTrace = new(illegalActions, joined1.Choices, joined1.FirstTurnBoundaryStepCount);
            bool acceptedIllegal = HotSuffixLns.TryVerifyJoinedRouteFromRoot(
                rootBundle, in hotPolicy, in evalLookup, rootCosts, in illegalTrace, HotEvalMode.Balanced, in suffixKey1, out _);

            if (acceptedTampered || acceptedIllegal)
            {
                Console.WriteLine(
                    $"[FAIL] Gate B2 {label} (SuffixLNS VerifyGate): failed to reject tampered/illegal route " +
                    $"(tampered={acceptedTampered}, illegal={acceptedIllegal}).");
                failures++;
            }
            else
            {
                Console.WriteLine($"[PASS] Gate B2 {label} (SuffixLNS VerifyGate): rejected tampered economic key & illegal action trace");
            }
        }

        // 3. End-to-end Coordinator Stage 4 (Suffix LNS active, node-capped) DOP=1 == DOP=N exact parity
        bool sawSuffix1 = false;
        bool sawSuffixN = false;
        SearchPolicySnapshot lnsBase = basePolicy with
        {
            EnableAnytimePortfolio = true,
            BudgetOverrideMilliseconds = 600_000,
            PortfolioMaxTotalExpandedNodes = 450_000,
            MeasurePhasePerformance = true,
        };
        SearchPolicySnapshot lnsP1 = lnsBase with
        {
            MaxDegreeOfParallelism = 1,
            Diagnostics = new SearchDiagnosticsSink(
                line => { if (line.Contains("[HotSearchSuffixLns]")) sawSuffix1 = true; },
                _ => { }),
        };
        SearchPolicySnapshot lnsPN = lnsBase with
        {
            MaxDegreeOfParallelism = parallelDop,
            Diagnostics = new SearchDiagnosticsSink(
                line => { if (line.Contains("[HotSearchSuffixLns]")) sawSuffixN = true; },
                _ => { }),
        };

        SolverResult c1 = HotSearchCoordinator.Solve(root, names, damage, lnsP1, CancellationToken.None, null);
        SolverResult cN = HotSearchCoordinator.Solve(root, names, damage, lnsPN, CancellationToken.None, null);
        bool coordExact = sawSuffix1 && sawSuffixN
            && RouteSignature(c1) == RouteSignature(cN)
            && c1.Continuations.SequenceEqual(cN.Continuations)
            && c1.ExactTerminalRouteKey == cN.ExactTerminalRouteKey
            && c1.TotalExpandedNodes == cN.TotalExpandedNodes
            && c1.TotalTransitionCount == cN.TotalTransitionCount
            && c1.TotalChoiceBranchesEvaluated == cN.TotalChoiceBranchesEvaluated
            && c1.StopReason == cN.StopReason
            && c1.ProjectedBattleHpLost == cN.ProjectedBattleHpLost
            && c1.PotionCount == cN.PotionCount
            && c1.BestNode.Score == cN.BestNode.Score;
        if (!coordExact)
        {
            Console.WriteLine(
                $"[FAIL] Gate B2 {label} (CoordinatorSuffixLNS): DOP=1 vs DOP={parallelDop} diverged or missed Suffix LNS: " +
                $"dop1=(lns={sawSuffix1},hp={c1.ProjectedBattleHpLost},pot={c1.PotionCount},nodes={c1.TotalExpandedNodes},stop={c1.StopReason}) " +
                $"dop{parallelDop}=(lns={sawSuffixN},hp={cN.ProjectedBattleHpLost},pot={cN.PotionCount},nodes={cN.TotalExpandedNodes},stop={cN.StopReason})");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[PASS] Gate B2 {label} (CoordinatorSuffixLNS): DOP=1 == DOP={parallelDop} exact with Suffix LNS active " +
                $"(hpLost={c1.ProjectedBattleHpLost}, pot={c1.PotionCount}, nodes={c1.TotalExpandedNodes}, stop={c1.StopReason})");
        }

        // 4. End-to-end live progress zero-interference exact parity + millisecond AdoptRoute takeover
        List<SolverProgress> observedProgress = [];
        SolverResult cWithProgress = HotSearchCoordinator.Solve(
            root, names, damage, lnsP1, CancellationToken.None, p => observedProgress.Add(p));
        HashSet<SearchPhaseKind> seenPhases = observedProgress
            .Select(p => p.PhaseKind)
            .Where(k => k != SearchPhaseKind.None)
            .ToHashSet();
        bool sawPreview = observedProgress.Any(p => p.SpeculativeRoutePreview is { Turns.Count: > 0 });
        bool sawSeed = observedProgress.Any(p => p.RouteAdoptionSeed != null);
        bool sawCurrentTurn = observedProgress.Any(p => p.CurrentTurnPreview != null);
        bool sawFocusTurn = observedProgress.Any(p => p.PhaseKind == SearchPhaseKind.RefiningEndgame && p.PhaseFocusTurn > 0);
        bool sawWonPreview = !c1.Snapshot.AllEnemiesDead || c1.Snapshot.PlayerDead
            || observedProgress.Any(p => p.SpeculativeRoutePreview is { Won: true, CombatEndedTurn: not null });
        bool progressExactParity = RouteSignature(c1) == RouteSignature(cWithProgress)
            && c1.Continuations.SequenceEqual(cWithProgress.Continuations)
            && c1.ExactTerminalRouteKey == cWithProgress.ExactTerminalRouteKey
            && c1.TotalExpandedNodes == cWithProgress.TotalExpandedNodes
            && c1.TotalTransitionCount == cWithProgress.TotalTransitionCount
            && c1.TotalChoiceBranchesEvaluated == cWithProgress.TotalChoiceBranchesEvaluated
            && c1.StopReason == cWithProgress.StopReason
            && c1.ProjectedBattleHpLost == cWithProgress.ProjectedBattleHpLost
            && c1.PotionCount == cWithProgress.PotionCount
            && c1.BestNode.Score == cWithProgress.BestNode.Score
            && cWithProgress.ResultScope == SolverResultScope.SearchCompletion
            && sawPreview && sawSeed && sawCurrentTurn && sawWonPreview
            && seenPhases.Count >= 2 && sawFocusTurn;
        if (!progressExactParity)
        {
            Console.WriteLine(
                $"[FAIL] Gate B2 {label} (LiveProgressParity): exact={RouteSignature(c1) == RouteSignature(cWithProgress)} " +
                $"nodes=({c1.TotalExpandedNodes},{cWithProgress.TotalExpandedNodes}) stop=({c1.StopReason},{cWithProgress.StopReason}) " +
                $"preview={sawPreview} seed={sawSeed} curTurn={sawCurrentTurn} wonPreview={sawWonPreview} " +
                $"phases=[{string.Join(",", seenPhases)}] focusTurn={sawFocusTurn} count={observedProgress.Count}");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[PASS] Gate B2 {label} (LiveProgressParity): progressCallback exact field-for-field parity " +
                $"(events={observedProgress.Count}, phases=[{string.Join(",", seenPhases)}], focusTurn={sawFocusTurn})");
        }

        SearchInteractionState adoptInteraction = new();
        adoptInteraction.ResetForSearch();
        SearchPolicySnapshot adoptPolicy = lnsP1 with
        {
            Interaction = adoptInteraction,
            PortfolioMaxTotalExpandedNodes = 1_500_000,
        };
        SolverRouteAdoptionSeed? adoptedSeed = null;
        long adoptRequestedMs = -1;
        Stopwatch adoptSw = Stopwatch.StartNew();
        SolverResult adoptedResult = HotSearchCoordinator.Solve(
            root, names, damage, adoptPolicy, CancellationToken.None, p =>
            {
                if (adoptedSeed == null && p.RouteAdoptionSeed is { } seed)
                {
                    adoptedSeed = seed;
                    adoptRequestedMs = adoptSw.ElapsedMilliseconds;
                    adoptInteraction.RequestAdoptRoute(seed);
                }
            });
        adoptSw.Stop();
        long takeoverLatencyMs = adoptRequestedMs >= 0 ? adoptSw.ElapsedMilliseconds - adoptRequestedMs : long.MaxValue;
        bool adoptOk = adoptedSeed != null
            && adoptedResult.ResultScope == SolverResultScope.RouteAdoption
            && !adoptedResult.IsPreliminary
            && adoptedResult.BestNode.Actions.Count == adoptedSeed.Actions.Count
            && takeoverLatencyMs <= 500
            && adoptedResult.TotalExpandedNodes <= c1.TotalExpandedNodes
            && !SearchProgressGuards.ShouldStoreInRouteCache(
                adoptedResult.ResultScope == SolverResultScope.SearchCompletion,
                stopRequested: false,
                isPreliminary: adoptedResult.IsPreliminary)
            && !SearchProgressGuards.ShouldObserveForBetterWorldline(
                showcaseMode: false,
                completedCSharpSearch: true,
                playerInputObserved: false,
                isSearchCompletion: adoptedResult.ResultScope == SolverResultScope.SearchCompletion,
                isPreliminary: adoptedResult.IsPreliminary);
        if (!adoptOk)
        {
            Console.WriteLine(
                $"[FAIL] Gate B2 {label} (AdoptRouteTakeover): seed={adoptedSeed != null} scope={adoptedResult.ResultScope} " +
                $"actions={adoptedResult.BestNode.Actions.Count}/{adoptedSeed?.Actions.Count ?? -1} " +
                $"latencyMs={takeoverLatencyMs} nodes={adoptedResult.TotalExpandedNodes}/{c1.TotalExpandedNodes}");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[PASS] Gate B2 {label} (AdoptRouteTakeover): scope={adoptedResult.ResultScope} " +
                $"takeoverLatency={takeoverLatencyMs} ms, nodes={adoptedResult.TotalExpandedNodes}/{c1.TotalExpandedNodes}");
        }

        return failures;
    }

    private static string RouteSignature(SolverResult r)
        => JsonSerializer.Serialize(new { r.BestNode.Actions, r.TurnSetupChoices });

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

    private static void VerifyCurseStatusEvalAndChoiceIntent()
    {
        // Shared bytecode table:
        // op 0 = AttackSingle (UseCardDamage)
        // op 1 = GainBlock (UseCardBlock)
        HotCardEffectOp[] ops =
        [
            new(HotCardOpKind.Attack, HotCardOpFlags.UseCardDamage),
            new(HotCardOpKind.GainBlock, HotCardOpFlags.UseCardBlock),
        ];

        HotCardDef MakeCard(
            ushort defId,
            string entry,
            CardType type,
            TargetType target,
            sbyte baseCost,
            HotCustomCardId cardId = HotCustomCardId.None,
            HotCardDomain domain = HotCardDomain.None,
            CardRarity rarity = CardRarity.Common,
            byte baseKeywords = 0,
            short baseDmg = 0,
            short upgDmg = 0,
            short baseBlk = 0,
            short upgBlk = 0,
            short baseMagic = 0,
            int opStart = 0,
            byte opCount = 0,
            bool isStrike = false,
            bool isDefend = false,
            bool gainsBlock = false,
            HotCalcVarKind calcVarKind = HotCalcVarKind.None)
        {
            return new HotCardDef
            {
                DefId = defId,
                CanonicalDefId = defId,
                CardId = cardId,
                CustomCardId = cardId,
                Domain = domain,
                Entry = entry,
                Type = type,
                Rarity = rarity,
                Target = target,
                BaseCost = baseCost,
                UpgradedCost = baseCost,
                BaseStarCost = -1,
                BaseKeywords = baseKeywords,
                BaseDamage = baseDmg,
                UpgradedDamage = upgDmg != 0 ? upgDmg : baseDmg,
                BaseBlock = baseBlk,
                UpgradedBlock = upgBlk != 0 ? upgBlk : baseBlk,
                BaseMagic = baseMagic,
                UpgradedMagic = baseMagic,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = type == CardType.Power ? (short)20 : (short)0,
                OpStart = opStart,
                OpCount = opCount,
                CalcVarKind = (byte)calcVarKind,
                CustomHandlerId = opCount == 0 ? (ushort)cardId : (ushort)0,
                OrderedVarNames = [],
                BaseVarValues = [],
                UpgradedVarValues = [],
                IsAllowedInBlitz = true,
                IsStrikeTag = isStrike,
                IsDefendTag = isDefend,
                GainsBlock = gainsBlock,
                MaxUpgradeLevel = 1,
            };
        }

        const byte KwEthUnp = (byte)(HotCardKeywordMask.Ethereal | HotCardKeywordMask.Unplayable);
        const byte KwUnp = (byte)HotCardKeywordMask.Unplayable;
        const byte KwRetUnp = (byte)(HotCardKeywordMask.Retain | HotCardKeywordMask.Unplayable);
        const byte KwExh = (byte)HotCardKeywordMask.Exhaust;

        HotCardDef[] cards =
        [
            null!,
            MakeCard(1, "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, domain: HotCardDomain.Silent, rarity: CardRarity.Basic, baseDmg: 6, opStart: 0, opCount: 1, isStrike: true),
            MakeCard(2, "DEFEND_SILENT", CardType.Skill, TargetType.Self, 1, domain: HotCardDomain.Silent, rarity: CardRarity.Basic, baseBlk: 5, opStart: 1, opCount: 1, isDefend: true, gainsBlock: true),
            MakeCard(3, "SURVIVOR", CardType.Skill, TargetType.Self, 1, HotCustomCardId.Survivor, HotCardDomain.Silent, CardRarity.Basic, baseBlk: 8, gainsBlock: true),
            MakeCard(4, "NEUTRALIZE", CardType.Attack, TargetType.AnyEnemy, 0, domain: HotCardDomain.Silent, rarity: CardRarity.Basic, baseDmg: 3, opStart: 0, opCount: 1),
            MakeCard(5, "ASCENDERS_BANE", CardType.Curse, TargetType.None, -1, HotCustomCardId.AscendersBane, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwEthUnp),
            MakeCard(6, "VOID", CardType.Status, TargetType.None, -1, HotCustomCardId.Void, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwEthUnp),
            MakeCard(7, "WOUND", CardType.Status, TargetType.None, -1, HotCustomCardId.Wound, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwUnp),
            MakeCard(8, "TRUE_GRIT", CardType.Skill, TargetType.Self, 1, HotCustomCardId.TrueGrit, HotCardDomain.Ironclad, CardRarity.Common, baseBlk: 7, upgBlk: 9, gainsBlock: true),
            MakeCard(9, "BURNING_PACT", CardType.Skill, TargetType.Self, 1, HotCustomCardId.BurningPact, HotCardDomain.Ironclad, CardRarity.Uncommon, baseMagic: 2),
            MakeCard(10, "DAGGER_THROW", CardType.Attack, TargetType.AnyEnemy, 1, HotCustomCardId.DaggerThrow, HotCardDomain.Silent, CardRarity.Common, baseDmg: 9),
            MakeCard(11, "FINISHER_SYNTH", CardType.Attack, TargetType.AnyEnemy, 0, domain: HotCardDomain.Silent, rarity: CardRarity.Rare, baseDmg: 20, opStart: 0, opCount: 1),
            MakeCard(12, "BODY_SLAM", CardType.Attack, TargetType.AnyEnemy, 0, HotCustomCardId.BodySlam, HotCardDomain.Ironclad, CardRarity.Common, calcVarKind: HotCalcVarKind.BodySlam),
            MakeCard(13, "GRAND_FINALE", CardType.Attack, TargetType.AllEnemies, 0, HotCustomCardId.GrandFinale, HotCardDomain.Silent, CardRarity.Rare, baseDmg: 50),
            MakeCard(14, "THINKING_AHEAD", CardType.Skill, TargetType.Self, 0, HotCustomCardId.ThinkingAhead, HotCardDomain.Colorless, CardRarity.Uncommon, baseMagic: 2),
            MakeCard(15, "HEAVY_BLADE_SYNTH", CardType.Attack, TargetType.AnyEnemy, 2, domain: HotCardDomain.Ironclad, rarity: CardRarity.Rare, baseDmg: 18, opStart: 0, opCount: 1),
            MakeCard(16, "EXPENSIVE_POWER_SYNTH", CardType.Power, TargetType.Self, 3, domain: HotCardDomain.Ironclad, rarity: CardRarity.Rare),
            MakeCard(17, "SLIMED", CardType.Status, TargetType.None, 1, HotCustomCardId.Slimed, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwExh),
            MakeCard(18, "BURN", CardType.Status, TargetType.None, -1, HotCustomCardId.Burn, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwUnp, baseDmg: 2, upgDmg: 4),
            MakeCard(19, "DECAY", CardType.Curse, TargetType.None, -1, HotCustomCardId.Decay, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp, baseDmg: 2),
            MakeCard(20, "BECKON", CardType.Status, TargetType.None, 1, HotCustomCardId.Beckon, HotCardDomain.Status, CardRarity.Status),
            MakeCard(21, "BAD_LUCK", CardType.Curse, TargetType.None, -1, HotCustomCardId.BadLuck, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(22, "REGRET", CardType.Curse, TargetType.None, -1, HotCustomCardId.Regret, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(23, "INFECTION", CardType.Status, TargetType.None, -1, HotCustomCardId.Infection, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwUnp),
            MakeCard(24, "TOXIC", CardType.Status, TargetType.None, 1, HotCustomCardId.Toxic, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwExh),
            MakeCard(25, "WITHER", CardType.Status, TargetType.None, -1, HotCustomCardId.Wither, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwUnp, baseDmg: 3),
            MakeCard(26, "DOUBT", CardType.Curse, TargetType.None, -1, HotCustomCardId.Doubt, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(27, "SHAME", CardType.Curse, TargetType.None, -1, HotCustomCardId.Shame, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(28, "DEBT", CardType.Curse, TargetType.None, -1, HotCustomCardId.Debt, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(29, "POOR_SLEEP", CardType.Curse, TargetType.None, -1, HotCustomCardId.PoorSleep, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwRetUnp),
            MakeCard(30, "SADNESS", CardType.Status, TargetType.None, -1, HotCustomCardId.Sadness, HotCardDomain.Status, CardRarity.Status, baseKeywords: KwRetUnp),
            MakeCard(31, "ENTHRALLED", CardType.Curse, TargetType.None, 2, HotCustomCardId.Enthralled, HotCardDomain.Curse, CardRarity.Curse),
            MakeCard(32, "NORMALITY", CardType.Curse, TargetType.None, -1, HotCustomCardId.Normality, HotCardDomain.Curse, CardRarity.Curse, baseKeywords: KwUnp),
            MakeCard(33, "BYRDONIS_EGG", CardType.Quest, TargetType.None, -1, HotCustomCardId.ByrdonisEgg, HotCardDomain.Quest, CardRarity.Quest, baseKeywords: KwUnp),
            MakeCard(34, "TACTICIAN", CardType.Skill, TargetType.None, -1, HotCustomCardId.Tactician, HotCardDomain.Silent, CardRarity.Uncommon, baseKeywords: KwUnp),
            MakeCard(35, "BIG_STRIKE_9", CardType.Attack, TargetType.AnyEnemy, 1, domain: HotCardDomain.Silent, rarity: CardRarity.Common, baseDmg: 9, opStart: 0, opCount: 1),
            MakeCard(36, "PURITY", CardType.Skill, TargetType.Self, 0, HotCustomCardId.Purity, HotCardDomain.Colorless, CardRarity.Uncommon, baseKeywords: KwExh, baseMagic: 3),
            MakeCard(37, "ACROBATICS", CardType.Skill, TargetType.Self, 1, HotCustomCardId.Acrobatics, HotCardDomain.Silent, CardRarity.Common, baseMagic: 3),
        ];

        HotPowerDef[] powers =
        [
            null!,
            MakeSyntheticPowerDef(1, HotPowerId.WeakPower, HotPowerDomain.Core, "WEAK_POWER", PowerType.Debuff, HotHookMask.ModifyDamageMultiplicative),
            MakeSyntheticPowerDef(2, HotPowerId.FrailPower, HotPowerDomain.Core, "FRAIL_POWER", PowerType.Debuff, HotHookMask.ModifyBlockMultiplicative),
            MakeSyntheticPowerDef(3, HotPowerId.FeelNoPainPower, HotPowerDomain.Ironclad, "FEEL_NO_PAIN_POWER", PowerType.Buff, HotHookMask.AfterCardExhausted),
            MakeSyntheticPowerDef(4, HotPowerId.DarkEmbracePower, HotPowerDomain.Ironclad, "DARK_EMBRACE_POWER", PowerType.Buff, HotHookMask.AfterCardExhausted | HotHookMask.AfterTurnEnd),
            MakeSyntheticPowerDef(5, HotPowerId.ToolsOfTheTradePower, HotPowerDomain.Silent, "TOOLS_OF_THE_TRADE_POWER", PowerType.Buff, HotHookMask.AfterSideTurnStart),
            MakeSyntheticPowerDef(6, HotPowerId.EntropyPower, HotPowerDomain.Necrobinder, "ENTROPY_POWER", PowerType.Buff, HotHookMask.AfterSideTurnStart),
            MakeSyntheticPowerDef(7, HotPowerId.TyrannyPower, HotPowerDomain.Regent, "TYRANNY_POWER", PowerType.Buff, HotHookMask.AfterSideTurnStart),
        ];

        HotPotionDef[] potions =
        [
            null!,
            new HotPotionDef { DefId = 1, PotionId = HotCustomPotionId.TouchOfInsanity, CustomPotionId = HotCustomPotionId.TouchOfInsanity, Entry = "TOUCH_OF_INSANITY", Rarity = PotionRarity.Rare, Target = TargetType.Self, CanHealPlayer = false, CanGenerateUnknown = false },
            new HotPotionDef { DefId = 2, PotionId = HotCustomPotionId.Ashwater, CustomPotionId = HotCustomPotionId.Ashwater, Entry = "ASHWATER", Rarity = PotionRarity.Uncommon, Target = TargetType.Self, CanHealPlayer = false, CanGenerateUnknown = false },
            new HotPotionDef { DefId = 3, PotionId = HotCustomPotionId.GamblersBrew, CustomPotionId = HotCustomPotionId.GamblersBrew, Entry = "GAMBLERS_BREW", Rarity = PotionRarity.Uncommon, Target = TargetType.Self, CanHealPlayer = false, CanGenerateUnknown = false },
        ];

        HotMonsterNode idleNode = new()
        {
            NodeId = 0,
            MoveId = "IDLE",
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = 0,
            Repeats = 0,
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
        HotMonsterNode attack8Node = new()
        {
            NodeId = 0,
            MoveId = "POKE8",
            NodeKind = HotMonsterNodeKind.Move,
            BaseDamage = 8,
            Repeats = 1,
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
        HotMonsterDef[] monsters =
        [
            null!,
            new HotMonsterDef { DefId = 1, Entry = "SYNTH_IDLE", TypeName = "SynthIdle", StateKind = HotMonsterStateKind.None, MachineIndex = 0, MinInitialHp = 30, MaxInitialHp = 100 },
            new HotMonsterDef { DefId = 2, Entry = "SYNTH_POKE8", TypeName = "SynthPoke8", StateKind = HotMonsterStateKind.None, MachineIndex = 1, MinInitialHp = 30, MaxInitialHp = 100 },
        ];
        HotMonsterMachine[] machines =
        [
            new HotMonsterMachine { MonsterDefId = 1, MonsterEntry = "SYNTH_IDLE", InitialNode = 0, Nodes = [idleNode], NodeById = new Dictionary<string, short> { ["IDLE"] = 0 } },
            new HotMonsterMachine { MonsterDefId = 2, MonsterEntry = "SYNTH_POKE8", InitialNode = 0, Nodes = [attack8Node], NodeById = new Dictionary<string, short> { ["POKE8"] = 0 } },
        ];

        HotRules BuildRulesWithOps()
        {
            HotRules baseRules = BuildSyntheticCombatRules(cards, powers, maxHandSize: 10);
            int maxPotEnum = Enum.GetValues<HotCustomPotionId>().Max(static x => (int)x);
            ushort[] potById = new ushort[maxPotEnum + 1];
            potById[(int)HotCustomPotionId.TouchOfInsanity] = 1;
            potById[(int)HotCustomPotionId.Ashwater] = 2;
            potById[(int)HotCustomPotionId.GamblersBrew] = 3;
            bool[] supCards = new bool[cards.Length];
            Array.Fill(supCards, true);
            bool[] supPowers = new bool[powers.Length];
            Array.Fill(supPowers, true);
            return new HotRules
            {
                Cards = baseRules.Cards,
                Powers = baseRules.Powers,
                Relics = baseRules.Relics,
                Potions = potions,
                Orbs = baseRules.Orbs,
                Enchantments = baseRules.Enchantments,
                Afflictions = baseRules.Afflictions,
                Monsters = monsters,
                EffectOps = ops,
                MonsterMachines = machines,
                CardDefIdByCardId = baseRules.CardDefIdByCardId,
                PowerDefIdByPowerId = baseRules.PowerDefIdByPowerId,
                PotionDefIdByPotionId = potById,
                ActiveRelicDefIds = [],
                ActiveRelics = [],
                StatefulRelicOrder = [],
                TrackedRelicOrder = [],
                RelicHooksByBit = baseRules.RelicHooksByBit,
                RelicDefIdToStateSlot = baseRules.RelicDefIdToStateSlot,
                StaticRelicHookMask = 0,
                RulesSnapshot = baseRules.RulesSnapshot,
                MaxHandSize = 10,
                EncounterGoldForfeited = false,
                BaseMaxEnergy = 3,
                BaseHandDraw = 5,
                EnemySlotNames = ["E0"],
                EnemyMonsterEntries = ["SYNTH_IDLE"],
                RootPets = [],
                RootAllyOwnerSlots = [],
                CoverageManifest = new HotCoverageManifest
                {
                    SupportedCardDefs = supCards,
                    SupportedPowerDefs = supPowers,
                    SupportedRelicDefs = [true],
                    SupportedMonsterDefs = [true, true, true],
                    IsRootFullySupported = true,
                    UnsupportedReasons = [],
                },
                CardDefIdByEntry = baseRules.CardDefIdByEntry,
                PowerDefIdByEntry = baseRules.PowerDefIdByEntry,
                RelicDefIdByEntry = baseRules.RelicDefIdByEntry,
                MonsterDefIdByEntry = new Dictionary<string, ushort>(StringComparer.Ordinal) { ["SYNTH_IDLE"] = 1, ["SYNTH_POKE8"] = 2 },
                WeakPowerDefId = 1,
                FrailPowerDefId = 2,
            };
        }

        HotRules rules = BuildRulesWithOps();
        HotEvalLookup lookup = new(rules);
        HotExecScratch scratch = new();

        HotCard MakeCardInst(ushort defId, ushort uid, byte upg = 0)
        {
            HotCardDef d = rules.Cards[defId];
            return new HotCard
            {
                CardDefId = defId,
                CardUid = uid,
                UpgradeLevel = upg,
                BaseEnergyCost = upg > 0 ? d.UpgradedCost : d.BaseCost,
                BaseStarCost = d.BaseStarCost,
                LocalKeywordsMask = (HotCardKeywordMask)d.BaseKeywords,
            };
        }

        CombatHotState MakeFightState(int enemyHp, int energy, ushort monsterDefId = 1, int playerHp = 70, int gold = 50)
        {
            CombatHotState st = CreateSyntheticPlayerTurnState(enemyHp: enemyHp, maxHandSize: 10);
            st.PlayerTurnNumber = 1;
            st.RoundNumber = 1;
            st.Energy = (short)energy;
            st.Counters[(int)HotCounterSlot.BaseMaxEnergy] = 3;
            st.Counters[(int)HotCounterSlot.BaseHandDraw] = 5;
            st.Player.CurrentHp = playerHp;
            st.Player.MaxHp = 80;
            st.Gold = gold;
            st.Enemies[0].MonsterDefId = monsterDefId;
            st.Enemies[0].CurrentMoveNode = 0;
            st.Enemies[0].Vital.CombatId = 10;
            st.Rng[(int)HotRngStream.Shuffle] = HotRng.CreateFromSeed(123456789UL);
            return st;
        }

        // --- 12A: Silent Survivor targeted discard (keeps AscendersBane & Void, discards redundant Strike/Defend) ---
        {
            CombatHotState s = MakeFightState(enemyHp: 28, energy: 3, monsterDefId: 2);
            HotPiles.AddCard(ref s, MakeCardInst(3, 1), HotPileKind.Hand, s.HandCount); // Survivor
            HotPiles.AddCard(ref s, MakeCardInst(5, 2), HotPileKind.Hand, s.HandCount); // AscendersBane
            HotPiles.AddCard(ref s, MakeCardInst(1, 3), HotPileKind.Hand, s.HandCount); // Strike
            HotPiles.AddCard(ref s, MakeCardInst(1, 4), HotPileKind.Hand, s.HandCount); // Strike
            HotPiles.AddCard(ref s, MakeCardInst(2, 5), HotPileKind.Hand, s.HandCount); // Defend
            HotPiles.AddCard(ref s, MakeCardInst(4, 6), HotPileKind.Hand, s.HandCount); // Neutralize(0)
            for (ushort u = 7; u <= 11; u++)
                HotPiles.AddCard(ref s, MakeCardInst(1, u), HotPileKind.Draw, s.DrawCount);

            // Verify mid-turn Evaluator ordering & Pareto protection directly after Survivor
            HotSearchPolicy pol = new(in s);
            CombatHotState branchDiscardBane = s;
            HotColdSidecar? cA = null;
            _ = HotCombatEngine.Step(ref branchDiscardBane, ref cA, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 2, 5)]);
            CombatHotState branchDiscardStrike = s;
            HotColdSidecar? cB = null;
            _ = HotCombatEngine.Step(ref branchDiscardStrike, ref cB, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 3, 1)]);

            HotFastSummary sumA = HotEvaluator.ExtractStage1(in branchDiscardBane, in pol);
            HotFastSummary sumB = HotEvaluator.ExtractStage1(in branchDiscardStrike, in pol);
            HotEvaluator.EvaluateState(in branchDiscardBane, cA, rules, in pol, in lookup, in sumA, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evA);
            HotEvaluator.EvaluateState(in branchDiscardStrike, cB, rules, in pol, in lookup, in sumB, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evB);
            Check(evB.BoardInvestment > evA.BoardInvestment,
                $"12A Survivor mid-turn Pareto protection failed: keepBane(BI={evB.BoardInvestment}) vs discardBane(BI={evA.BoardInvestment}).");

            // At 0 remaining energy (end-of-turn boundary), keeping AscendersBane strictly dominates on BOTH Score and BoardInvestment.
            CombatHotState endA = branchDiscardBane;
            endA.Energy = 0;
            CombatHotState endB = branchDiscardStrike;
            endB.Energy = 0;
            HotEvaluator.EvaluateState(in endA, cA, rules, in pol, in lookup, HotEvaluator.ExtractStage1(in endA, in pol), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evEndA);
            HotEvaluator.EvaluateState(in endB, cB, rules, in pol, in lookup, HotEvaluator.ExtractStage1(in endB, in pol), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evEndB);
            Check(evEndB.Score > evEndA.Score && evEndB.BoardInvestment > evEndA.BoardInvestment,
                $"12A Survivor turn-end Score/BI failed: keepBane(Score={evEndB.Score},BI={evEndB.BoardInvestment}) vs discardBane(Score={evEndA.Score},BI={evEndA.BoardInvestment}).");

            // End-to-end solver check: must win and NOT discard AscendersBane
            HotRootBundle bundle = new(rules, s, null);
            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(bundle, 32, 4000, enableTurnBoundaryRollouts: true, out HotStepTrace trace, out HotRouteKey key),
                "12A Silent Survivor synthetic search failed.");
            Check(key.Won, "12A Silent Survivor should win.");
            bool sawSurvivorChoice = false;
            for (int i = 0; i < trace.Actions.Length; i++)
            {
                if (trace.Choices[i] is { Length: > 0 } chs)
                {
                    sawSurvivorChoice = true;
                    Check(chs[0].CardDefId != 5,
                        $"12A Silent Survivor wrongly discarded AscendersBane (choice defId={chs[0].CardDefId})!");
                    break;
                }
            }
            Check(sawSurvivorChoice, "12A Silent Survivor trace did not contain Survivor discard choice.");

            // Void in hand with Survivor: must also keep Void to self-exhaust
            CombatHotState sVoid = MakeFightState(enemyHp: 28, energy: 3, monsterDefId: 2);
            HotPiles.AddCard(ref sVoid, MakeCardInst(3, 1), HotPileKind.Hand, sVoid.HandCount); // Survivor
            HotPiles.AddCard(ref sVoid, MakeCardInst(6, 2), HotPileKind.Hand, sVoid.HandCount); // Void
            HotPiles.AddCard(ref sVoid, MakeCardInst(1, 3), HotPileKind.Hand, sVoid.HandCount); // Strike
            HotPiles.AddCard(ref sVoid, MakeCardInst(1, 4), HotPileKind.Hand, sVoid.HandCount); // Strike
            HotPiles.AddCard(ref sVoid, MakeCardInst(2, 5), HotPileKind.Hand, sVoid.HandCount); // Defend
            for (ushort u = 6; u <= 10; u++)
                HotPiles.AddCard(ref sVoid, MakeCardInst(1, u), HotPileKind.Draw, sVoid.DrawCount);
            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sVoid, null), 32, 4000, true, out HotStepTrace traceV, out HotRouteKey keyV) && keyV.Won,
                "12A Silent Void Survivor search failed.");
            for (int i = 0; i < traceV.Actions.Length; i++)
            {
                if (traceV.Choices[i] is { Length: > 0 } chs)
                {
                    Check(chs[0].CardDefId != 6, "12A Silent Survivor wrongly rescued Void into discard pile!");
                    break;
                }
            }
        }

        // --- 12B: Ironclad TrueGrit+ & BurningPact double-thinning (exhausts Wound/Strike, keeps AscendersBane) ---
        {
            CombatHotState sGrit = MakeFightState(enemyHp: 24, energy: 3, monsterDefId: 2);
            HotPiles.AddCard(ref sGrit, MakeCardInst(8, 1, upg: 1), HotPileKind.Hand, sGrit.HandCount); // TrueGrit+
            HotPiles.AddCard(ref sGrit, MakeCardInst(5, 2), HotPileKind.Hand, sGrit.HandCount);         // AscendersBane
            HotPiles.AddCard(ref sGrit, MakeCardInst(7, 3), HotPileKind.Hand, sGrit.HandCount);         // Wound
            HotPiles.AddCard(ref sGrit, MakeCardInst(1, 4), HotPileKind.Hand, sGrit.HandCount);         // Strike
            HotPiles.AddCard(ref sGrit, MakeCardInst(1, 5), HotPileKind.Hand, sGrit.HandCount);         // Strike
            for (ushort u = 6; u <= 10; u++)
                HotPiles.AddCard(ref sGrit, MakeCardInst(1, u), HotPileKind.Draw, sGrit.DrawCount);

            HotSearchPolicy polG = new(in sGrit);
            CombatHotState exhBane = sGrit;
            HotColdSidecar? c1 = null;
            _ = HotCombatEngine.Step(ref exhBane, ref c1, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 2, 5)]);
            CombatHotState exhWound = sGrit;
            HotColdSidecar? c2 = null;
            _ = HotCombatEngine.Step(ref exhWound, ref c2, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 3, 7)]);

            HotFastSummary sum1 = HotEvaluator.ExtractStage1(in exhBane, in polG);
            HotFastSummary sum2 = HotEvaluator.ExtractStage1(in exhWound, in polG);
            HotEvaluator.EvaluateState(in exhBane, c1, rules, in polG, in lookup, in sum1, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures ev1);
            HotEvaluator.EvaluateState(in exhWound, c2, rules, in polG, in lookup, in sum2, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures ev2);
            Check(ev2.Score > ev1.Score && ev2.BoardInvestment > ev1.BoardInvestment,
                $"12B TrueGrit+ double-thin eval failed: exhWound(Score={ev2.Score},BI={ev2.BoardInvestment}) vs exhBane(Score={ev1.Score},BI={ev1.BoardInvestment}).");

            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sGrit, null), 32, 4000, true, out HotStepTrace traceG, out HotRouteKey keyG) && keyG.Won,
                "12B TrueGrit+ synthetic search failed.");
            bool sawGritChoice = false;
            for (int i = 0; i < traceG.Actions.Length; i++)
            {
                if (traceG.Choices[i] is { Length: > 0 } chs)
                {
                    sawGritChoice = true;
                    Check(chs[0].CardDefId == 7,
                        $"12B TrueGrit+ should exhaust Wound(7) for double-thin, got defId={chs[0].CardDefId}.");
                    break;
                }
            }
            Check(sawGritChoice, "12B TrueGrit+ trace did not contain exhaust choice.");

            // BurningPact with AscendersBane + redundant Strikes: exhaust Strike for double-thin
            CombatHotState sPact = MakeFightState(enemyHp: 24, energy: 2, monsterDefId: 1);
            HotPiles.AddCard(ref sPact, MakeCardInst(9, 1), HotPileKind.Hand, sPact.HandCount); // BurningPact
            HotPiles.AddCard(ref sPact, MakeCardInst(5, 2), HotPileKind.Hand, sPact.HandCount); // AscendersBane
            HotPiles.AddCard(ref sPact, MakeCardInst(1, 3), HotPileKind.Hand, sPact.HandCount); // Strike
            HotPiles.AddCard(ref sPact, MakeCardInst(1, 4), HotPileKind.Hand, sPact.HandCount); // Strike
            HotPiles.AddCard(ref sPact, MakeCardInst(2, 5), HotPileKind.Hand, sPact.HandCount); // Defend
            for (ushort u = 6; u <= 10; u++)
                HotPiles.AddCard(ref sPact, MakeCardInst(1, u), HotPileKind.Draw, sPact.DrawCount);

            HotSearchPolicy polP = new(in sPact);
            CombatHotState pactBane = sPact;
            HotColdSidecar? pc1 = null;
            _ = HotCombatEngine.Step(ref pactBane, ref pc1, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 2, 5)]);
            CombatHotState pactStrike = sPact;
            HotColdSidecar? pc2 = null;
            _ = HotCombatEngine.Step(ref pactStrike, ref pc2, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                [new HotChoiceSelection(HotChoiceKind.HandCard, 3, 1)]);
            HotFastSummary psum1 = HotEvaluator.ExtractStage1(in pactBane, in polP);
            HotFastSummary psum2 = HotEvaluator.ExtractStage1(in pactStrike, in polP);
            HotEvaluator.EvaluateState(in pactBane, pc1, rules, in polP, in lookup, in psum1, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures pev1);
            HotEvaluator.EvaluateState(in pactStrike, pc2, rules, in polP, in lookup, in psum2, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures pev2);
            Check(pev2.BoardInvestment > pev1.BoardInvestment,
                $"12B BurningPact mid-turn Pareto protection failed: exhStrike(BI={pev2.BoardInvestment}) vs exhBane(BI={pev1.BoardInvestment}).");
            // After EndTurn resolves (AscendersBane self-exhausts), exhausting Strike beats exhausting AscendersBane on BOTH Score and BoardInvestment!
            CombatHotState pEnd1 = pactBane;
            HotColdSidecar? pe1 = pc1;
            _ = HotCombatEngine.Step(ref pEnd1, ref pe1, rules, scratch, HotAction.EndTurn());
            CombatHotState pEnd2 = pactStrike;
            HotColdSidecar? pe2 = pc2;
            _ = HotCombatEngine.Step(ref pEnd2, ref pe2, rules, scratch, HotAction.EndTurn());
            HotEvaluator.EvaluateState(in pEnd1, pe1, rules, in polP, in lookup, HotEvaluator.ExtractStage1(in pEnd1, in polP), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures pevEnd1);
            HotEvaluator.EvaluateState(in pEnd2, pe2, rules, in polP, in lookup, HotEvaluator.ExtractStage1(in pEnd2, in polP), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures pevEnd2);
            Check(pevEnd2.Score > pevEnd1.Score && pevEnd2.BoardInvestment >= pevEnd1.BoardInvestment,
                $"12B BurningPact post-turn-end double-thin eval failed: exhStrike(Score={pevEnd2.Score},BI={pevEnd2.BoardInvestment}) vs exhBane(Score={pevEnd1.Score},BI={pevEnd1.BoardInvestment}).");
        }

        // --- 12C: ANTI-HARD-BAN REACHABILITY REDLINE (all 3 genius-line exceptions MUST remain 100% reachable) ---
        {
            // 12C-1: All-core hand Turn-1 lethal via Acrobatics (sole playable opening card draws 3 required lethal cards;
            // MUST explicitly discard AscendersBane from {AscendersBane, Strike9, Strike9, Neutralize} for 9+9+3=21 lethal!)
            CombatHotState sCoreUnique = MakeFightState(enemyHp: 21, energy: 3, monsterDefId: 2);
            HotPiles.AddCard(ref sCoreUnique, MakeCardInst(37, 1), HotPileKind.Hand, sCoreUnique.HandCount); // Acrobatics(1, draw 3, discard 1)
            HotPiles.AddCard(ref sCoreUnique, MakeCardInst(5, 2), HotPileKind.Hand, sCoreUnique.HandCount);  // AscendersBane
            HotPiles.AddCard(ref sCoreUnique, MakeCardInst(35, 3), HotPileKind.Draw, sCoreUnique.DrawCount); // Strike9(1, 9)
            HotPiles.AddCard(ref sCoreUnique, MakeCardInst(35, 4), HotPileKind.Draw, sCoreUnique.DrawCount); // Strike9(1, 9)
            HotPiles.AddCard(ref sCoreUnique, MakeCardInst(4, 5), HotPileKind.Draw, sCoreUnique.DrawCount);  // Neutralize(0, 3)
            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sCoreUnique, null), 32, 2000, true, out HotStepTrace traceCoreU, out HotRouteKey keyCoreU),
                "12C-1 Unique all-core lethal search failed.");
            Check(keyCoreU.Won && keyCoreU.CombatEndedTurn == 1,
                $"12C-1 Unique all-core lethal must win on Turn 1 (won={keyCoreU.Won}, turn={keyCoreU.CombatEndedTurn}).");
            bool discardedBaneCore = false;
            for (int i = 0; i < traceCoreU.Choices.Length; i++)
            {
                if (traceCoreU.Choices[i] is { Length: > 0 } chs && chs[0].CardDefId == 5)
                    discardedBaneCore = true;
            }
            Check(discardedBaneCore, "12C-1 Anti-hard-ban failed: solver MUST discard AscendersBane when all other hand cards are required for Turn-1 lethal.");

            // 12C-2a: Immediate DarkEmbrace mid-turn draw lethal (must exhaust AscendersBane!)
            CombatHotState sDe = MakeFightState(enemyHp: 26, energy: 2, monsterDefId: 2);
            sDe.Powers[sDe.PowerCount++] = new HotPower { OwnerSlot = 0, PowerDefId = 4, Amount = 1 }; // DarkEmbracePower
            sDe.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in sDe, rules);
            HotPiles.AddCard(ref sDe, MakeCardInst(8, 1, upg: 1), HotPileKind.Hand, sDe.HandCount); // TrueGrit+(1)
            HotPiles.AddCard(ref sDe, MakeCardInst(5, 2), HotPileKind.Hand, sDe.HandCount);         // AscendersBane
            HotPiles.AddCard(ref sDe, MakeCardInst(1, 3), HotPileKind.Hand, sDe.HandCount);         // Strike(1, 6 dmg)
            HotPiles.AddCard(ref sDe, MakeCardInst(11, 4), HotPileKind.Draw, sDe.DrawCount);        // Finisher(0, 20 dmg)
            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sDe, null), 32, 2000, true, out HotStepTrace traceDe, out HotRouteKey keyDe),
                "12C-2a DarkEmbrace lethal search failed.");
            Check(keyDe.Won && keyDe.CombatEndedTurn == 1,
                $"12C-2a DarkEmbrace must win Turn 1 (won={keyDe.Won}, turn={keyDe.CombatEndedTurn}).");
            bool exhBaneDe = false;
            for (int i = 0; i < traceDe.Choices.Length; i++)
            {
                if (traceDe.Choices[i] is { Length: > 0 } chs && chs[0].CardDefId == 5)
                    exhBaneDe = true;
            }
            Check(exhBaneDe, "12C-2a Anti-hard-ban failed: solver MUST exhaust AscendersBane to trigger immediate DarkEmbrace lethal draw.");

            // 12C-2b: Immediate FeelNoPain + BodySlam lethal (must exhaust AscendersBane!)
            CombatHotState sFnp = MakeFightState(enemyHp: 19, energy: 1, monsterDefId: 2);
            sFnp.Powers[sFnp.PowerCount++] = new HotPower { OwnerSlot = 0, PowerDefId = 3, Amount = 10 }; // FeelNoPain(10)
            sFnp.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in sFnp, rules);
            HotPiles.AddCard(ref sFnp, MakeCardInst(8, 1, upg: 1), HotPileKind.Hand, sFnp.HandCount); // TrueGrit+(1, 9 blk)
            HotPiles.AddCard(ref sFnp, MakeCardInst(5, 2), HotPileKind.Hand, sFnp.HandCount);         // AscendersBane
            HotPiles.AddCard(ref sFnp, MakeCardInst(12, 3), HotPileKind.Hand, sFnp.HandCount);        // BodySlam(0)
            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sFnp, null), 32, 2000, true, out HotStepTrace traceFnp, out HotRouteKey keyFnp),
                "12C-2b FeelNoPain+BodySlam lethal search failed.");
            Check(keyFnp.Won && keyFnp.CombatEndedTurn == 1,
                $"12C-2b FeelNoPain+BodySlam must win Turn 1 (won={keyFnp.Won}, turn={keyFnp.CombatEndedTurn}).");
            bool exhBaneFnp = false;
            for (int i = 0; i < traceFnp.Choices.Length; i++)
            {
                if (traceFnp.Choices[i] is { Length: > 0 } chs && chs[0].CardDefId == 5)
                    exhBaneFnp = true;
            }
            Check(exhBaneFnp, "12C-2b Anti-hard-ban failed: solver MUST exhaust AscendersBane for immediate FeelNoPain+BodySlam lethal.");

            // 12C-3: GrandFinale curse-rescue deck alignment (10-card deck vs 9-card unwinnable deck!)
            // 10 cards total: Hand={Survivor, AscendersBane, GrandFinale(50 dmg), Defend, Defend}, Draw={5x Defend}.
            // Rescuing AscendersBane keeps deck at 10 (2*5), so Turn 4 draws final 5 cards with DrawCount==0 -> GrandFinale kills!
            // Letting AscendersBane self-exhaust drops deck to 9 (gcd(9,5)=1) where DrawCount==4 forever -> impossible to win!
            CombatHotState sGf = MakeFightState(enemyHp: 50, energy: 1, monsterDefId: 1);
            HotPiles.AddCard(ref sGf, MakeCardInst(3, 1), HotPileKind.Hand, sGf.HandCount);  // Survivor
            HotPiles.AddCard(ref sGf, MakeCardInst(5, 2), HotPileKind.Hand, sGf.HandCount);  // AscendersBane
            HotPiles.AddCard(ref sGf, MakeCardInst(13, 3), HotPileKind.Hand, sGf.HandCount); // GrandFinale
            HotPiles.AddCard(ref sGf, MakeCardInst(2, 4), HotPileKind.Hand, sGf.HandCount);  // Defend
            HotPiles.AddCard(ref sGf, MakeCardInst(2, 5), HotPileKind.Hand, sGf.HandCount);  // Defend
            for (ushort u = 6; u <= 10; u++)
                HotPiles.AddCard(ref sGf, MakeCardInst(2, u), HotPileKind.Draw, sGf.DrawCount);

            // Pick a deterministic shuffle seed where GrandFinale lands in the second 5-card batch on Turn 3/4.
            bool foundSeed = false;
            for (uint seed = 1; seed <= 64; seed++)
            {
                CombatHotState probe = sGf;
                probe.Rng[(int)HotRngStream.Shuffle] = HotRng.CreateFromSeed(seed);
                HotColdSidecar? pc = null;
                _ = HotCombatEngine.Step(ref probe, ref pc, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1),
                    [new HotChoiceSelection(HotChoiceKind.HandCard, 2, 5)]); // rescue AscendersBane
                _ = HotCombatEngine.Step(ref probe, ref pc, rules, scratch, HotAction.EndTurn()); // Turn 2: 5 Defends
                _ = HotCombatEngine.Step(ref probe, ref pc, rules, scratch, HotAction.EndTurn()); // Turn 3: shuffle 10 -> draw 5
                _ = HotCombatEngine.Step(ref probe, ref pc, rules, scratch, HotAction.EndTurn()); // Turn 4: draw last 5 (DrawCount==0)
                if (probe.DrawCount == 0)
                {
                    for (int h = 0; h < probe.HandCount; h++)
                    {
                        if (probe.Cards[h].CardDefId == 13)
                        {
                            sGf.Rng[(int)HotRngStream.Shuffle] = HotRng.CreateFromSeed(seed);
                            foundSeed = true;
                            break;
                        }
                    }
                }
                if (foundSeed)
                    break;
            }
            Check(foundSeed, "12C-3 Failed to find deterministic GrandFinale Turn-4 seed.");

            Check(HotSearchCoordinator.TrySolveSyntheticHotRootForTest(new HotRootBundle(rules, sGf, null), 64, 6000, true, out HotStepTrace traceGf, out HotRouteKey keyGf),
                "12C-3 GrandFinale curse-rescue search failed.");
            Check(keyGf.Won, "12C-3 Anti-hard-ban failed: solver MUST find the GrandFinale curse-rescue victory!");
            bool rescuedBaneGf = false;
            for (int i = 0; i < traceGf.Choices.Length; i++)
            {
                if (traceGf.Choices[i] is { Length: > 0 } chs && chs[0].CardDefId == 5)
                {
                    rescuedBaneGf = true;
                    break;
                }
            }
            Check(rescuedBaneGf, "12C-3 Anti-hard-ban failed: GrandFinale win must rescue (discard) AscendersBane on Turn 1.");
        }

        // --- 12D: HotChoiceIntent & HotRolloutEvaluator collateral regressions ---
        {
            HotChoiceSelection[] optBuf = new HotChoiceSelection[16];

            // 12D-1: ThinkingAhead -> HotChoiceIntent.PutOnDrawTop, Rollout picks expensive Rare Attack NOT AscendersBane/Wound!
            CombatHotState sTa = MakeFightState(enemyHp: 40, energy: 1);
            HotPiles.AddCard(ref sTa, MakeCardInst(14, 1), HotPileKind.Hand, sTa.HandCount); // ThinkingAhead(0)
            HotPiles.AddCard(ref sTa, MakeCardInst(5, 2), HotPileKind.Hand, sTa.HandCount);  // AscendersBane
            HotPiles.AddCard(ref sTa, MakeCardInst(7, 3), HotPileKind.Hand, sTa.HandCount);  // Wound
            HotPiles.AddCard(ref sTa, MakeCardInst(15, 4), HotPileKind.Hand, sTa.HandCount); // HeavyBlade(2, Rare)
            HotPiles.AddCard(ref sTa, MakeCardInst(1, 5), HotPileKind.Draw, sTa.DrawCount);
            HotPiles.AddCard(ref sTa, MakeCardInst(2, 6), HotPileKind.Draw, sTa.DrawCount);
            HotColdSidecar? taCold = null;
            HotStepResult taRes = HotCombatEngine.Step(ref sTa, ref taCold, rules, scratch, new HotAction(HotActionKind.PlayCard, 0, -1));
            Check(taRes.NeedsChoice && scratch.PendingChoiceIntent == HotChoiceIntent.PutOnDrawTop,
                $"12D-1 ThinkingAhead expected PendingChoiceIntent=PutOnDrawTop, got {scratch.PendingChoiceIntent}.");
            int taOpts = HotCombatEngine.EnumerateChoiceOptions(in sTa, taCold, rules, scratch, optBuf);
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sTa, taCold, rules, in lookup, scratch.PendingChoiceKind, scratch.PendingChoiceIntent,
                    scratch.PendingChoiceSourceCardDefId, scratch.PendingChoiceMin, scratch.PendingChoiceMax,
                    unblockedIncoming: 0, hasRetainHand: false, hasActiveSandpit: false, optBuf, taOpts, default, out HotChoiceSelection taPick)
                && taPick.CardDefId == 15,
                $"12D-1 ThinkingAhead rollout must put HeavyBlade(15) on draw top, got defId={taPick.CardDefId}.");

            // 12D-2: TouchOfInsanity (sourceCardDefId == 0) -> HotChoiceIntent.Discount, Rollout picks 3-cost Power!
            CombatHotState sToi = MakeFightState(enemyHp: 40, energy: 3);
            sToi.PotionSlotCount = 1;
            sToi.Potions[0] = 1; // TouchOfInsanity
            HotPiles.AddCard(ref sToi, MakeCardInst(17, 1), HotPileKind.Hand, sToi.HandCount); // Slimed(1)
            HotPiles.AddCard(ref sToi, MakeCardInst(1, 2), HotPileKind.Hand, sToi.HandCount);  // Strike(1)
            HotPiles.AddCard(ref sToi, MakeCardInst(16, 3), HotPileKind.Hand, sToi.HandCount); // ExpensivePower(3, Rare)
            HotColdSidecar? toiCold = null;
            HotStepResult toiRes = HotCombatEngine.Step(ref sToi, ref toiCold, rules, scratch, HotAction.UsePotion(0, -1));
            Check(toiRes.NeedsChoice && scratch.PendingChoiceSourceCardDefId == 0 && scratch.PendingChoiceIntent == HotChoiceIntent.Discount,
                $"12D-2 TouchOfInsanity expected source=0 & intent=Discount, got source={scratch.PendingChoiceSourceCardDefId} intent={scratch.PendingChoiceIntent}.");
            int toiOpts = HotCombatEngine.EnumerateChoiceOptions(in sToi, toiCold, rules, scratch, optBuf);
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sToi, toiCold, rules, in lookup, scratch.PendingChoiceKind, scratch.PendingChoiceIntent,
                    scratch.PendingChoiceSourceCardDefId, scratch.PendingChoiceMin, scratch.PendingChoiceMax,
                    unblockedIncoming: 0, hasRetainHand: false, hasActiveSandpit: false, optBuf, toiOpts, default, out HotChoiceSelection toiPick)
                && toiPick.CardDefId == 16,
                $"12D-2 TouchOfInsanity rollout must pick 3-cost Power(16), got defId={toiPick.CardDefId}.");

            // 12D-3: Ashwater & GamblersBrew (sourceCardDefId == 0) intent tagging + Purity optional exhaust stops on AscendersBane
            CombatHotState sAsh = MakeFightState(enemyHp: 40, energy: 3);
            sAsh.PotionSlotCount = 2;
            sAsh.Potions[0] = 2; // Ashwater
            sAsh.Potions[1] = 3; // GamblersBrew
            HotPiles.AddCard(ref sAsh, MakeCardInst(5, 1), HotPileKind.Hand, sAsh.HandCount);  // AscendersBane
            HotPiles.AddCard(ref sAsh, MakeCardInst(15, 2), HotPileKind.Hand, sAsh.HandCount); // HeavyBlade(Rare)
            HotColdSidecar? ashCold = null;
            CombatHotState sAshRun = sAsh;
            HotStepResult ashRes = HotCombatEngine.Step(ref sAshRun, ref ashCold, rules, scratch, HotAction.UsePotion(0, -1));
            Check(ashRes.NeedsChoice && scratch.PendingChoiceIntent == HotChoiceIntent.Exhaust,
                $"12D-3 Ashwater expected Exhaust intent, got {scratch.PendingChoiceIntent}.");
            int ashOpts = HotCombatEngine.EnumerateChoiceOptions(in sAshRun, ashCold, rules, scratch, optBuf);
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sAshRun, ashCold, rules, in lookup, scratch.PendingChoiceKind, scratch.PendingChoiceIntent,
                    scratch.PendingChoiceSourceCardDefId, scratch.PendingChoiceMin, scratch.PendingChoiceMax,
                    unblockedIncoming: 0, hasRetainHand: false, hasActiveSandpit: false, optBuf, ashOpts, default, out HotChoiceSelection ashPick)
                && ashPick.Kind == HotChoiceKind.None,
                $"12D-3 Optional Ashwater without exhaust synergy should skip AscendersBane (None), got kind={ashPick.Kind} defId={ashPick.CardDefId}.");

            // With DarkEmbrace active, optional Ashwater CAN pick AscendersBane for immediate mid-turn draw!
            CombatHotState sAshDe = sAsh;
            sAshDe.Powers[sAshDe.PowerCount++] = new HotPower { OwnerSlot = 0, PowerDefId = 4, Amount = 1 };
            sAshDe.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in sAshDe, rules);
            HotColdSidecar? ashDeCold = null;
            _ = HotCombatEngine.Step(ref sAshDe, ref ashDeCold, rules, scratch, HotAction.UsePotion(0, -1));
            int ashDeOpts = HotCombatEngine.EnumerateChoiceOptions(in sAshDe, ashDeCold, rules, scratch, optBuf);
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sAshDe, ashDeCold, rules, in lookup, scratch.PendingChoiceKind, scratch.PendingChoiceIntent,
                    scratch.PendingChoiceSourceCardDefId, scratch.PendingChoiceMin, scratch.PendingChoiceMax,
                    unblockedIncoming: 0, hasRetainHand: false, hasActiveSandpit: false, optBuf, ashDeOpts, default, out HotChoiceSelection ashDePick)
                && ashDePick.CardDefId == 5,
                $"12D-3 Optional Ashwater WITH DarkEmbrace should exhaust AscendersBane(5), got kind={ashDePick.Kind} defId={ashDePick.CardDefId}.");

            CombatHotState sGb = sAsh;
            HotColdSidecar? gbCold = null;
            HotStepResult gbRes = HotCombatEngine.Step(ref sGb, ref gbCold, rules, scratch, HotAction.UsePotion(1, -1));
            Check(gbRes.NeedsChoice && scratch.PendingChoiceIntent == HotChoiceIntent.DiscardAndDraw,
                $"12D-3 GamblersBrew expected DiscardAndDraw intent, got {scratch.PendingChoiceIntent}.");

            // Tactician preferred over Strike on Discard, protected on Exhaust
            CombatHotState sTac = MakeFightState(enemyHp: 40, energy: 2);
            HotPiles.AddCard(ref sTac, MakeCardInst(34, 1), HotPileKind.Hand, sTac.HandCount); // Tactician
            HotPiles.AddCard(ref sTac, MakeCardInst(1, 2), HotPileKind.Hand, sTac.HandCount);  // Strike
            HotChoiceSelection[] tacOpts = [new(HotChoiceKind.HandCard, 1, 34), new(HotChoiceKind.HandCard, 2, 1)];
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sTac, null, rules, in lookup, HotChoiceKind.HandCard, HotChoiceIntent.Discard, 3, 1, 1, 0, false, false, tacOpts, 2, default, out HotChoiceSelection tacDisc)
                && tacDisc.CardDefId == 34,
                $"12D-3 Discard rollout should pick Tactician(34), got defId={tacDisc.CardDefId}.");
            Check(HotRolloutEvaluator.TryPickDeterministicGreedyChoice(
                    in sTac, null, rules, in lookup, HotChoiceKind.HandCard, HotChoiceIntent.Exhaust, 8, 1, 1, 0, false, false, tacOpts, 2, default, out HotChoiceSelection tacExh)
                && tacExh.CardDefId == 1,
                $"12D-3 Exhaust rollout should burn Strike(1) instead of Tactician(34), got defId={tacExh.CardDefId}.");
        }

        // --- 12E: All 11 HasTurnEndInHandEffect + Quest + Sticky Retain + Void double clutter + 0 B alloc ---
        {
            CombatHotState baseHand = MakeFightState(enemyHp: 40, energy: 0, monsterDefId: 1, playerHp: 70, gold: 50);
            HotPiles.AddCard(ref baseHand, MakeCardInst(1, 1), HotPileKind.Hand, baseHand.HandCount);
            HotPiles.AddCard(ref baseHand, MakeCardInst(2, 2), HotPileKind.Hand, baseHand.HandCount);
            HotSearchPolicy polBase = new(in baseHand);
            HotFastSummary sumBase = HotEvaluator.ExtractStage1(in baseHand, in polBase);
            HotEvaluator.EvaluateState(in baseHand, null, rules, in polBase, in lookup, in sumBase, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evBase);

            // Every single one of the 11 turn-end hazards MUST score strictly worse than a plain Wound dead draw!
            CombatHotState withWound = baseHand;
            HotPiles.AddCard(ref withWound, MakeCardInst(7, 50), HotPileKind.Hand, withWound.HandCount);
            HotFastSummary sumWound = HotEvaluator.ExtractStage1(in withWound, in polBase);
            HotEvaluator.EvaluateState(in withWound, null, rules, in polBase, in lookup, in sumWound, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evWound);

            ushort[] all11Hazards = [18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28];
            for (int i = 0; i < all11Hazards.Length; i++)
            {
                ushort hDef = all11Hazards[i];
                CombatHotState stH = baseHand;
                HotPiles.AddCard(ref stH, MakeCardInst(hDef, 50), HotPileKind.Hand, stH.HandCount);
                HotFastSummary sumH = HotEvaluator.ExtractStage1(in stH, in polBase);
                HotEvaluator.EvaluateState(in stH, null, rules, in polBase, in lookup, in sumH, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evH);
                Check(evH.Score < evWound.Score,
                    $"12E Turn-end hazard {rules.Cards[hDef].Entry} (Score={evH.Score}) must score strictly lower than plain Wound (Score={evWound.Score}).");
            }

            // BadLuck (13 unblockable) at 13 HP must trigger lethal guard!
            CombatHotState badLuckLethal = MakeFightState(enemyHp: 40, energy: 0, monsterDefId: 1, playerHp: 13);
            HotPiles.AddCard(ref badLuckLethal, MakeCardInst(21, 1), HotPileKind.Hand, badLuckLethal.HandCount);
            HotSearchPolicy polBl = new(in badLuckLethal);
            HotFastSummary sumBl = HotEvaluator.ExtractStage1(in badLuckLethal, in polBl);
            HotEvaluator.EvaluateState(in badLuckLethal, null, rules, in polBl, in lookup, in sumBl, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evBl);
            Check(evBl.Score < -3_000_000L, $"12E BadLuck lethal at 13 HP must trigger lethal guard, got Score={evBl.Score}.");

            // Sticky Retain dead draws (PoorSleep & Sadness) strictly worse than Wound in hand
            foreach (ushort stickyDef in new ushort[] { 29, 30, 31, 32 })
            {
                CombatHotState stS = baseHand;
                HotPiles.AddCard(ref stS, MakeCardInst(stickyDef, 50), HotPileKind.Hand, stS.HandCount);
                HotFastSummary sumS = HotEvaluator.ExtractStage1(in stS, in polBase);
                HotEvaluator.EvaluateState(in stS, null, rules, in polBase, in lookup, in sumS, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evS);
                Check(evS.Score < evWound.Score,
                    $"12E Sticky/lock clutter {rules.Cards[stickyDef].Entry} (Score={evS.Score}) must score strictly lower than Wound (Score={evWound.Score}).");
            }

            // CardType.Quest (ByrdonisEgg): penalized in hand/deck & rewarded as permanentGoodThinned when exhausted
            CombatHotState questHand = baseHand;
            HotPiles.AddCard(ref questHand, MakeCardInst(33, 50), HotPileKind.Hand, questHand.HandCount);
            HotSearchPolicy polQ = new(in questHand);
            HotFastSummary sumQh = HotEvaluator.ExtractStage1(in questHand, in polQ);
            HotEvaluator.EvaluateState(in questHand, null, rules, in polQ, in lookup, in sumQh, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evQh);

            CombatHotState questExh = baseHand;
            HotPiles.AddCard(ref questExh, MakeCardInst(33, 50), HotPileKind.Exhaust, questExh.ExhaustCount);
            HotFastSummary sumQe = HotEvaluator.ExtractStage1(in questExh, in polQ);
            HotEvaluator.EvaluateState(in questExh, null, rules, in polQ, in lookup, in sumQe, 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evQe);
            Check(evQh.Score < evBase.Score && evQe.Score > evBase.Score && evQe.BoardInvestment > evQh.BoardInvestment,
                $"12E Quest card (ByrdonisEgg) eval failed: hand={evQh.Score}/BI={evQh.BoardInvestment}, base={evBase.Score}, exh={evQe.Score}/BI={evQe.BoardInvestment}.");

            // Void in discard pile strictly worse than AscendersBane in discard pile (double deckClutter)
            CombatHotState baneDisc = baseHand;
            HotPiles.AddCard(ref baneDisc, MakeCardInst(5, 50), HotPileKind.Discard, baneDisc.DiscardCount);
            CombatHotState voidDisc = baseHand;
            HotPiles.AddCard(ref voidDisc, MakeCardInst(6, 50), HotPileKind.Discard, voidDisc.DiscardCount);
            HotEvaluator.EvaluateState(in baneDisc, null, rules, in polBase, in lookup, HotEvaluator.ExtractStage1(in baneDisc, in polBase), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evBd);
            HotEvaluator.EvaluateState(in voidDisc, null, rules, in polBase, in lookup, HotEvaluator.ExtractStage1(in voidDisc, in polBase), 0, 1, HotEvalMode.Balanced, out HotEvalFeatures evVd);
            Check(evVd.Score == evBd.Score - 4_500L,
                $"12E Void in discard expected -4500 delta vs AscendersBane in discard, got {evVd.Score - evBd.Score}.");

            // Zero-allocation check on HotEvaluator.EvaluateState with full hazard hand
            CombatHotState allocState = baseHand;
            HotPiles.AddCard(ref allocState, MakeCardInst(21, 51), HotPileKind.Hand, allocState.HandCount);
            HotPiles.AddCard(ref allocState, MakeCardInst(26, 52), HotPileKind.Hand, allocState.HandCount);
            HotPiles.AddCard(ref allocState, MakeCardInst(28, 53), HotPileKind.Hand, allocState.HandCount);
            HotPiles.AddCard(ref allocState, MakeCardInst(5, 54), HotPileKind.Hand, allocState.HandCount);
            HotFastSummary allocSum = HotEvaluator.ExtractStage1(in allocState, in polBase);
            HotEvaluator.EvaluateState(in allocState, null, rules, in polBase, in lookup, in allocSum, 0, 1, HotEvalMode.Balanced, out _);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            HotEvaluator.EvaluateState(in allocState, null, rules, in polBase, in lookup, in allocSum, 0, 1, HotEvalMode.Balanced, out _);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Check(allocAfter - allocBefore == 0,
                $"12E HotEvaluator.EvaluateState allocated {allocAfter - allocBefore} bytes (expected 0).");
        }
    }

    private static void VerifyV0115Semantics()
    {
        static HotCardDef MakeCard(
            ushort defId,
            string entry,
            CardType type,
            TargetType target,
            sbyte baseCost,
            short baseDamage = 0,
            short upgradedDamage = 0,
            short baseBlock = 0,
            short upgradedBlock = 0,
            short baseMagic = 0,
            short upgradedMagic = 0,
            HotCardKeywordMask baseKeywords = HotCardKeywordMask.None,
            byte melodyTagMask = 0,
            bool gainsBlock = false,
            HotCustomCardId cardId = HotCustomCardId.None,
            HotCustomCardId? customCardId = null,
            HotCardDomain domain = HotCardDomain.None,
            int opStart = 0,
            byte opCount = 0,
            string[]? varNames = null,
            decimal[]? baseVars = null,
            decimal[]? upgradedVars = null,
            byte var0Index = 0xFF,
            byte var1Index = 0xFF)
        {
            HotCustomCardId resolvedCustom = customCardId ?? cardId;
            return new HotCardDef
            {
                DefId = defId,
                CanonicalDefId = defId,
                CardId = cardId,
                CustomCardId = resolvedCustom,
                Domain = domain,
                Entry = entry,
                Type = type,
                Target = target,
                BaseCost = baseCost,
                UpgradedCost = baseCost,
                BaseStarCost = -1,
                BaseKeywords = (byte)baseKeywords,
                BaseDamage = baseDamage,
                UpgradedDamage = upgradedDamage != 0 ? upgradedDamage : baseDamage,
                BaseBlock = baseBlock,
                UpgradedBlock = upgradedBlock != 0 ? upgradedBlock : baseBlock,
                BaseMagic = baseMagic,
                UpgradedMagic = upgradedMagic != 0 ? upgradedMagic : baseMagic,
                BaseHits = 1,
                UpgradedHits = 1,
                HookMask = HotHookMask.None,
                CanHealPlayer = false,
                CanGenerateUnknown = false,
                SetupWeight = 0,
                OpStart = opStart,
                OpCount = opCount,
                CalcVarKind = 0,
                CustomHandlerId = (ushort)resolvedCustom,
                OrderedVarNames = varNames ?? [],
                BaseVarValues = baseVars ?? [],
                UpgradedVarValues = upgradedVars ?? baseVars ?? [],
                Var0Index = var0Index,
                Var1Index = var1Index,
                IsAllowedInBlitz = true,
                GainsBlock = gainsBlock,
                MelodyTagMask = melodyTagMask,
            };
        }

        static HotPowerDef MakeCatalogPower(ushort defId, HotPowerId powerId, HotPowerSpecialKind specialKind = HotPowerSpecialKind.None)
        {
            HotPowerCatalogEntry cat = HotPowerCatalog.Get(powerId);
            return new HotPowerDef
            {
                DefId = defId,
                PowerId = powerId,
                Domain = cat.Domain,
                Entry = cat.Entry,
                Type = cat.Type,
                HookMask = cat.HookMask,
                CanHealPlayer = cat.CanHealPlayer,
                HasRelevantTurnStartAmount = cat.HasRelevantTurnStartAmount,
                HasRelevantSkipDurationTick = cat.HasRelevantSkipDurationTick,
                SetupWeight = cat.SetupWeight,
                OrderedVarNames = [],
                DefaultVarValues = [],
                SpecialKind = specialKind,
                InstanceType = cat.InstanceType,
                StackType = cat.StackType,
            };
        }

        static HotMonsterMachine MakeIdleMachine(ushort monsterDefId = 1, string entry = "SYNTH_IDLE")
            => new()
            {
                MonsterDefId = monsterDefId,
                MonsterEntry = entry,
                InitialNode = 0,
                Nodes = [MakeLinearMoveNode(0, "IDLE_MOVE", damage: 0, repeats: 0, nextNode: 0)],
                NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["IDLE_MOVE"] = 0 },
            };

        static HotRules BuildRules(
            HotCardDef[] cards,
            HotPowerDef[] powers,
            HotRelicId[]? activeRelicIds = null,
            HotCardEffectOp[]? effectOps = null,
            HotMonsterDef[]? monsters = null,
            HotMonsterMachine[]? machines = null,
            int enemyCount = 1)
        {
            int maxCardEnum = Enum.GetValues<HotCustomCardId>().Max(static x => (int)x);
            ushort[] cardDefIdByCardId = new ushort[maxCardEnum + 1];
            Dictionary<string, ushort> cardByEntry = new(StringComparer.Ordinal);
            for (int i = 1; i < cards.Length; i++)
            {
                HotCardDef c = cards[i];
                if (c.CardId != HotCustomCardId.None)
                    cardDefIdByCardId[(int)c.CardId] = c.DefId;
                cardByEntry[c.Entry] = c.DefId;
            }

            int maxPowerEnum = Enum.GetValues<HotPowerId>().Max(static x => (int)x);
            ushort[] powerDefIdByPowerId = new ushort[maxPowerEnum + 1];
            Dictionary<string, ushort> powerByEntry = new(StringComparer.Ordinal);
            for (int i = 1; i < powers.Length; i++)
            {
                HotPowerDef p = powers[i];
                if (p.PowerId != HotPowerId.None)
                    powerDefIdByPowerId[(int)p.PowerId] = p.DefId;
                powerByEntry[p.Entry] = p.DefId;
            }

            HotRelicId[] relicIds = activeRelicIds ?? [];
            HotRelicDef[] relics = new HotRelicDef[relicIds.Length + 1];
            ushort[] activeRelicDefIds = new ushort[relicIds.Length];
            HotActiveRelic[] activeRelics = new HotActiveRelic[relicIds.Length];
            Dictionary<ushort, byte> relicDefIdToStateSlot = new();
            Dictionary<string, ushort> relicByEntry = new(StringComparer.Ordinal);
            int maxRelicEnum = (int)HotRelicId.Count;
            ushort[] relicDefIdByRelicId = new ushort[maxRelicEnum];
            byte[] relicStateSlotByRelicId = new byte[maxRelicEnum];
            Array.Fill(relicStateSlotByRelicId, (byte)0xFF);
            bool[] hasActiveRelicByRelicId = new bool[maxRelicEnum];
            List<byte> statefulOrder = [];
            List<byte> trackedOrder = [];
            byte nextStateSlot = 0;

            for (int i = 0; i < relicIds.Length; i++)
            {
                HotRelicId rid = relicIds[i];
                HotRelicCatalogEntry cat = HotRelicCatalog.Get(rid);
                ushort defId = (ushort)(i + 1);
                byte stateSlot = (cat.IsStateful || cat.IsTracked) ? nextStateSlot++ : (byte)0xFF;
                HotRelicSpecialKind special = rid switch
                {
                    HotRelicId.ConductorsBaton => HotRelicSpecialKind.ConductorsBaton,
                    HotRelicId.LizardTail => HotRelicSpecialKind.LizardTail,
                    _ => HotRelicSpecialKind.None,
                };
                relics[defId] = new HotRelicDef
                {
                    DefId = defId,
                    RelicId = rid,
                    Entry = cat.Entry,
                    HookMask = cat.HookMask,
                    IsStateful = cat.IsStateful,
                    IsTracked = cat.IsTracked,
                    CanHealPlayer = cat.CanHealPlayer,
                    CanGenerateUnknown = cat.CanGenerateUnknown,
                    SpecialKind = special,
                };
                activeRelicDefIds[i] = defId;
                activeRelics[i] = new HotActiveRelic(defId, stateSlot);
                if (stateSlot != 0xFF)
                    relicDefIdToStateSlot[defId] = stateSlot;
                relicByEntry[cat.Entry] = defId;
                relicDefIdByRelicId[(int)rid] = defId;
                relicStateSlotByRelicId[(int)rid] = stateSlot;
                hasActiveRelicByRelicId[(int)rid] = true;
                if (cat.IsStateful)
                    statefulOrder.Add((byte)i);
                if (cat.IsTracked)
                    trackedOrder.Add((byte)i);
            }

            byte[][] relicHooksByBit = new byte[64][];
            ulong staticRelicHookMask = 0UL;
            for (int b = 0; b < 64; b++)
            {
                ulong bit = 1UL << b;
                List<byte> subs = [];
                for (int i = 0; i < activeRelicDefIds.Length; i++)
                {
                    if (((ulong)relics[activeRelicDefIds[i]].HookMask & bit) != 0)
                    {
                        subs.Add((byte)i);
                        staticRelicHookMask |= bit;
                    }
                }
                relicHooksByBit[b] = subs.ToArray();
            }

            HotMonsterMachine[] resolvedMachines = machines ?? [MakeIdleMachine()];
            HotMonsterDef[] resolvedMonsters;
            if (monsters != null)
            {
                resolvedMonsters = monsters;
            }
            else
            {
                resolvedMonsters = new HotMonsterDef[resolvedMachines.Length + 1];
                for (int i = 0; i < resolvedMachines.Length; i++)
                {
                    ushort defId = (ushort)(i + 1);
                    resolvedMonsters[defId] = new HotMonsterDef
                    {
                        DefId = defId,
                        MonsterId = HotMonsterId.None,
                        Entry = resolvedMachines[i].MonsterEntry,
                        TypeName = resolvedMachines[i].MonsterEntry,
                        StateKind = HotMonsterStateKind.None,
                        MachineIndex = i,
                    };
                }
            }

            Dictionary<string, ushort> monsterByEntry = new(StringComparer.Ordinal);
            for (int i = 1; i < resolvedMonsters.Length; i++)
                monsterByEntry[resolvedMonsters[i].Entry] = resolvedMonsters[i].DefId;

            string[] slotNames = new string[enemyCount];
            string[] monsterEntries = new string[enemyCount];
            for (int e = 0; e < enemyCount; e++)
            {
                slotNames[e] = $"E{e}";
                monsterEntries[e] = resolvedMachines[0].MonsterEntry;
            }

            bool[] supCards = new bool[cards.Length];
            Array.Fill(supCards, true);
            bool[] supPowers = new bool[powers.Length];
            Array.Fill(supPowers, true);
            bool[] supRelics = new bool[relics.Length];
            Array.Fill(supRelics, true);
            bool[] supMonsters = new bool[resolvedMonsters.Length];
            Array.Fill(supMonsters, true);

            return new HotRules
            {
                Cards = cards,
                Powers = powers,
                Relics = relics,
                Potions = [null!],
                Orbs = [null!],
                Enchantments = [null!],
                Afflictions = [null!],
                Monsters = resolvedMonsters,
                EffectOps = effectOps ?? [],
                MonsterMachines = resolvedMachines,
                CardDefIdByCardId = cardDefIdByCardId,
                PowerDefIdByPowerId = powerDefIdByPowerId,
                RelicDefIdByRelicId = relicDefIdByRelicId,
                RelicStateSlotByRelicId = relicStateSlotByRelicId,
                HasActiveRelicByRelicId = hasActiveRelicByRelicId,
                ActiveRelicDefIds = activeRelicDefIds,
                ActiveRelics = activeRelics,
                StatefulRelicOrder = statefulOrder.ToArray(),
                TrackedRelicOrder = trackedOrder.ToArray(),
                RelicHooksByBit = relicHooksByBit,
                RelicDefIdToStateSlot = relicDefIdToStateSlot,
                StaticRelicHookMask = staticRelicHookMask,
                RulesSnapshot = new HotCombatRulesSnapshot(GameMode.Standard, 0, 0, null),
                MaxHandSize = 10,
                EncounterGoldForfeited = false,
                BaseMaxEnergy = 5,
                BaseHandDraw = 5,
                EnemySlotNames = slotNames,
                EnemyMonsterEntries = monsterEntries,
                RootPets = [],
                RootAllyOwnerSlots = [],
                CoverageManifest = new HotCoverageManifest
                {
                    SupportedCardDefs = supCards,
                    SupportedPowerDefs = supPowers,
                    SupportedRelicDefs = supRelics,
                    SupportedMonsterDefs = supMonsters,
                    IsRootFullySupported = true,
                    UnsupportedReasons = [],
                },
                CardDefIdByEntry = cardByEntry,
                PowerDefIdByEntry = powerByEntry,
                RelicDefIdByEntry = relicByEntry,
                MonsterDefIdByEntry = monsterByEntry,
                VulnerablePowerDefId = powerDefIdByPowerId[(int)HotPowerId.VulnerablePower],
                WeakPowerDefId = powerDefIdByPowerId[(int)HotPowerId.WeakPower],
                FrailPowerDefId = powerDefIdByPowerId[(int)HotPowerId.FrailPower],
                StrengthPowerDefId = powerDefIdByPowerId[(int)HotPowerId.StrengthPower],
                DexterityPowerDefId = powerDefIdByPowerId[(int)HotPowerId.DexterityPower],
                ThornsPowerDefId = powerDefIdByPowerId[(int)HotPowerId.ThornsPower],
            };
        }

        static CombatHotState MakeState(int enemyHp, int enemyCount = 1, ushort monsterDefId = 1, byte relicStateCount = 0)
        {
            CombatHotState s = CreateSyntheticPlayerTurnState(enemyHp);
            s.Energy = 10;
            s.RelicStateCount = relicStateCount;
            s.EnemyCount = (byte)enemyCount;
            s.RosterCount = (byte)enemyCount;
            for (int e = 0; e < enemyCount; e++)
            {
                s.ActiveEnemyRoster[e] = (byte)e;
                s.Enemies[e] = new HotEnemy
                {
                    Vital = new HotCreature
                    {
                        CombatId = (uint)(10 + e),
                        CurrentHp = enemyHp,
                        MaxHp = Math.Max(enemyHp, 100),
                        Flags = HotCreatureFlags.Alive | HotCreatureFlags.ActiveInRoster,
                        SlotIdx = (byte)(3 + e),
                    },
                    MonsterDefId = monsterDefId,
                    CurrentMoveNode = 0,
                    DeathPhase = HotDeathPhase.None,
                    Flags = HotEnemyFlags.Awake,
                };
            }
            return s;
        }

        static int FindHandDef(in CombatHotState s, ushort defId)
        {
            for (int i = 0; i < s.HandCount; i++)
            {
                if (s.Cards[i].CardDefId == defId)
                    return i;
            }
            return -1;
        }

        static HotCard MakeInst(ushort defId, ushort uid, sbyte cost = 0, byte upgradeLevel = 0, HotCardKeywordMask localKeywords = HotCardKeywordMask.None, HotCardFlags flags = HotCardFlags.None)
            => new()
            {
                CardDefId = defId,
                CardUid = uid,
                UpgradeLevel = upgradeLevel,
                BaseEnergyCost = cost,
                BaseStarCost = -1,
                LocalKeywordsMask = localKeywords,
                Flags = flags,
            };

        static void CheckThrowsUnsupported(Action action, string label)
        {
            bool threw = false;
            try
            {
                action();
            }
            catch (PredictionUnsupportedException)
            {
                threw = true;
            }
            Check(threw, $"v0.115.0 expected PredictionUnsupportedException for {label}.");
        }

        HotExecScratch scratch = new();

        // A. MelodyResets fail-closed bounds + Stage 2A power catalog hook masks
        Check(HotFoolState.MaxMelodyResets == 32, $"Expected MaxMelodyResets=32, got {HotFoolState.MaxMelodyResets}.");
        HotFoolState.EnsureMelodyResetSupported(0);
        HotFoolState.EnsureMelodyResetSupported(31);
        Check(HotFoolState.GetMelodyCompletionBit(0) == 1 && HotFoolState.GetMelodyCompletionBit(31) == (1 << 31),
            "HotFoolState.GetMelodyCompletionBit returned unexpected bitmask.");
        CheckThrowsUnsupported(() => HotFoolState.EnsureMelodyResetSupported(32), "EnsureMelodyResetSupported(32)");
        CheckThrowsUnsupported(() => HotFoolState.EnsureMelodyResetSupported(255), "EnsureMelodyResetSupported(255)");
        CheckThrowsUnsupported(() => HotFoolState.EnsureMelodyResetSupported(-1), "EnsureMelodyResetSupported(-1)");
        CheckThrowsUnsupported(() => _ = HotFoolState.GetMelodyCompletionBit(32), "GetMelodyCompletionBit(32)");
        Check(HotPowerCatalog.Get(HotPowerId.DislikeYouPower).HookMask
            == (HotHookMask.ModifyDamageMultiplicative | HotHookMask.BeforeAttack | HotHookMask.AfterAttack),
            "DislikeYouPower hook mask mismatch.");
        Check(HotPowerCatalog.Get(HotPowerId.KiVersePower).HookMask == HotHookMask.ModifyCardPlayCount,
            "KiVersePower hook mask mismatch.");
        HotPowerCatalogEntry showOffCat = HotPowerCatalog.Get(HotPowerId.ShowOffPower);
        Check(showOffCat.HookMask == (HotHookMask.BeforeAttack | HotHookMask.AfterDeath | HotHookMask.AfterAttack | HotHookMask.AfterCardPlayed)
            && showOffCat.InstanceType == PowerInstanceType.Instanced,
            "ShowOffPower hook mask or InstanceType mismatch.");
        Check(HotPowerCatalog.Get(HotPowerId.TaintedPower).HookMask
            == (HotHookMask.ModifyDamageAdditive | HotHookMask.BeforeSideTurnStart),
            "TaintedPower hook mask mismatch.");
        Check(HotPowerCatalog.Get(HotPowerId.YahPower).HookMask == HotHookMask.BeforeAttack,
            "YahPower hook mask mismatch.");

        // B. SteadyCadence (fallback 0 + unconditional LoseAll + >=32 fail-closed), melody multi-trigger,
        //    TunePower (Aim without CombatCardSelection RNG), ViolentChordPower (single-target + CombatTargets RNG),
        //    and nested LostLutePower auto-playing SteadyCadence.
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "SYNTH_WAH", CardType.Skill, TargetType.Self, 0, melodyTagMask: 1 << 0),
                MakeCard(2, "SYNTH_CHO", CardType.Skill, TargetType.Self, 0, melodyTagMask: 1 << 1),
                MakeCard(3, "SYNTH_KI", CardType.Skill, TargetType.Self, 0, melodyTagMask: 1 << 2),
                MakeCard(4, "STEADY_CADENCE", CardType.Skill, TargetType.Self, 0,
                    baseKeywords: HotCardKeywordMask.Exhaust, cardId: HotCustomCardId.SteadyCadence, domain: HotCardDomain.Fool),
                MakeCard(5, "DUMMY", CardType.Skill, TargetType.Self, 0),
            ];
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.LostLutePower),
                MakeCatalogPower(2, HotPowerId.LullabyPower, HotPowerSpecialKind.Lullaby),
                MakeCatalogPower(3, HotPowerId.MotifPower),
                MakeCatalogPower(4, HotPowerId.SongPathPower),
                MakeCatalogPower(5, HotPowerId.TunePower),
                MakeCatalogPower(6, HotPowerId.ViolentChordPower),
                MakeCatalogPower(7, HotPowerId.AimPower, HotPowerSpecialKind.Aim),
                MakeCatalogPower(8, HotPowerId.ConductorsBatonPower),
            ];
            HotRules rules = BuildRules(cards, powers, activeRelicIds: [HotRelicId.ConductorsBaton], enemyCount: 2);
            byte batonSlot = rules.GetRelicStateSlot(HotRelicId.ConductorsBaton);

            // B1: SteadyCadence with empty var table uses CalculationBase fallback 0 and still records LoseAll.
            CombatHotState sZero = MakeState(enemyHp: 100, enemyCount: 2, relicStateCount: 1);
            HotColdSidecar? cZero = null;
            HotPiles.AddCard(ref sZero, MakeInst(4, 1, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Hand, sZero.HandCount);
            HotPiles.AddCard(ref sZero, MakeInst(5, 2), HotPileKind.Draw, sZero.DrawCount);
            HotPiles.AddCard(ref sZero, MakeInst(5, 3), HotPileKind.Draw, sZero.DrawCount);
            HotStepResult rZero = HotCombatEngine.Step(ref sZero, ref cZero, rules, scratch, HotAction.PlayCard(0, -1));
            Check(rZero.Executed && !rZero.NeedsChoice && sZero.HandCount == 0 && sZero.DrawCount == 2
                && sZero.ExhaustCount == 1 && sZero.Fool.MelodyResets == 1,
                $"B1 SteadyCadence 0-melody mismatch: hand={sZero.HandCount}, draw={sZero.DrawCount}, exh={sZero.ExhaustCount}, resets={sZero.Fool.MelodyResets}.");

            // B1b: Resetting from 31 -> 32 fails closed with PredictionUnsupportedException.
            CombatHotState sLimit = MakeState(enemyHp: 100, enemyCount: 2, relicStateCount: 1);
            HotColdSidecar? cLimit = null;
            sLimit.Fool.MelodyResets = HotFoolState.MaxMelodyResets - 1;
            HotPiles.AddCard(ref sLimit, MakeInst(4, 1, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Hand, sLimit.HandCount);
            bool limitThrew = false;
            try
            {
                _ = HotCombatEngine.Step(ref sLimit, ref cLimit, rules, scratch, HotAction.PlayCard(0, -1));
            }
            catch (PredictionUnsupportedException)
            {
                limitThrew = true;
            }
            Check(limitThrew, "B1b SteadyCadence resetting MelodyResets 31 -> 32 must throw PredictionUnsupportedException.");

            // B2: Wah -> Cho -> Ki -> Dummy -> SteadyCadence -> Wah -> Cho -> Ki
            CombatHotState s = MakeState(enemyHp: 100, enemyCount: 2, relicStateCount: 1);
            HotColdSidecar? cold = null;
            s.Rng[(int)HotRngStream.CombatTargets] = HotRng.CreateFromSeed(12_345UL);
            s.Rng[(int)HotRngStream.CombatCardSelection] = HotRng.CreateFromSeed(67_890UL);
            HotRngState selRng0 = s.Rng[(int)HotRngStream.CombatCardSelection];
            int tgtCounter0 = s.Rng[(int)HotRngStream.CombatTargets].Counter;

            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.LullabyPower, 16);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.MotifPower, 1);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.SongPathPower, 5);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.TunePower, 8);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.ViolentChordPower, 7);

            ushort[] handSeq = [1, 2, 3, 5, 4, 1, 2, 3];
            for (int i = 0; i < handSeq.Length; i++)
            {
                HotCardKeywordMask kw = handSeq[i] == 4 ? HotCardKeywordMask.Exhaust : HotCardKeywordMask.None;
                HotPiles.AddCard(ref s, MakeInst(handSeq[i], (ushort)(i + 1), localKeywords: kw), HotPileKind.Hand, s.HandCount);
            }
            for (int i = 0; i < 12; i++)
                HotPiles.AddCard(ref s, MakeInst(5, (ushort)(20 + i)), HotPileKind.Draw, s.DrawCount);

            void PlayDef(ushort defId)
            {
                int idx = FindHandDef(in s, defId);
                Check(idx >= 0, $"B2 missing card defId={defId} in hand.");
                HotStepResult step = HotCombatEngine.Step(ref s, ref cold, rules, scratch, HotAction.PlayCard(idx, -1));
                Check(step.Executed && !step.NeedsChoice, $"B2 PlayCard defId={defId} failed.");
            }

            PlayDef(1); // Wah #1
            int d0 = 100 - s.Enemies[0].Vital.CurrentHp;
            int d1 = 100 - s.Enemies[1].Vital.CurrentHp;
            int tgtCounter1 = s.Rng[(int)HotRngStream.CombatTargets].Counter;
            Check((d0 == 7 && d1 == 0) || (d0 == 0 && d1 == 7),
                $"B2 ViolentChord #1 expected single-target 7 dmg, got ({d0}, {d1}).");
            Check(tgtCounter1 > tgtCounter0, $"B2 ViolentChord #1 must advance CombatTargets RNG ({tgtCounter0} -> {tgtCounter1}).");

            PlayDef(2); // Cho #1
            Check(s.Player.Block == 5, $"B2 SongPath #1 expected Block=5, got {s.Player.Block}.");

            PlayDef(3); // Ki #1
            HotRngState selRng1 = s.Rng[(int)HotRngStream.CombatCardSelection];
            Check(selRng1.Counter == selRng0.Counter && selRng1.S0 == selRng0.S0 && selRng1.S1 == selRng0.S1,
                "B2 TunePower #1 must not advance CombatCardSelection RNG.");
            Check(HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.AimPower) == 8,
                "B2 TunePower #1 expected AimPower=8.");
            Check(s.Player.Block == 21, $"B2 Lullaby #1 expected Block=21 (5+16), got {s.Player.Block}.");
            Check(s.RelicStates[batonSlot].Current == 0b01
                && HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.ConductorsBatonPower) == 1,
                $"B2 ConductorsBaton #1 mismatch: mask=0x{s.RelicStates[batonSlot].Current:X}.");

            // Clear baton buff and confirm non-resetting play does not re-trigger completion bit 0.
            HotCombatEngine.SetPowerAmount(ref s, rules, 0, rules.GetPowerDefId(HotPowerId.ConductorsBatonPower), 0);
            PlayDef(5); // Dummy
            Check(s.Player.Block == 21 && HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.ConductorsBatonPower) == 0,
                "B2 completion bit 0 unexpectedly re-triggered before SteadyCadence reset.");

            PlayDef(4); // SteadyCadence resets melodies (draws 3)
            Check(s.Fool.MelodyResets == 1
                && s.Fool.MelodyStarted[0] == 0 && s.Fool.MelodyStarted[1] == 0 && s.Fool.MelodyStarted[2] == 0
                && s.DrawCount == 6,
                $"B2 SteadyCadence reset mismatch: resets={s.Fool.MelodyResets}, draw={s.DrawCount}.");

            PlayDef(1); // Wah #2
            int totalDmg2 = (100 - s.Enemies[0].Vital.CurrentHp) + (100 - s.Enemies[1].Vital.CurrentHp);
            Check(totalDmg2 == 14 && s.Rng[(int)HotRngStream.CombatTargets].Counter > tgtCounter1,
                $"B2 ViolentChord #2 mismatch: totalDmg={totalDmg2}.");

            PlayDef(2); // Cho #2
            Check(s.Player.Block == 26, $"B2 SongPath #2 expected Block=26, got {s.Player.Block}.");

            PlayDef(3); // Ki #2
            HotRngState selRng2 = s.Rng[(int)HotRngStream.CombatCardSelection];
            Check(selRng2.Counter == selRng0.Counter && selRng2.S0 == selRng0.S0 && selRng2.S1 == selRng0.S1,
                "B2 TunePower #2 must not advance CombatCardSelection RNG.");
            Check(HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.AimPower) == 16
                && s.Player.Block == 42
                && s.RelicStates[batonSlot].Current == 0b11
                && HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.ConductorsBatonPower) == 1
                && s.DrawCount == 3,
                $"B2 second cycle mismatch: aim={HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.AimPower)}, blk={s.Player.Block}, baton=0x{s.RelicStates[batonSlot].Current:X}, draw={s.DrawCount}.");

            HotStepResult endRes = HotCombatEngine.Step(ref s, ref cold, rules, scratch, HotAction.EndTurn());
            Check(endRes.Executed && !endRes.NeedsChoice && s.Fool.MelodyResets == 0,
                $"B2 EndTurn expected MelodyResets=0, got {s.Fool.MelodyResets}.");

            // B3: Nested LostLute auto-play of SteadyCadence preserves outer Ki play's CardPlayStarted snapshot.
            CombatHotState sNest = MakeState(enemyHp: 100, enemyCount: 2, relicStateCount: 1);
            HotColdSidecar? cNest = null;
            sNest.Fool.MelodyStarted[0] = 1;
            sNest.Fool.MelodyStarted[1] = 1;
            HotCombatEngine.ApplyPowerById(ref sNest, ref cNest, rules, scratch, 0, 0, HotPowerId.LostLutePower, 1);
            HotCombatEngine.ApplyPowerById(ref sNest, ref cNest, rules, scratch, 0, 0, HotPowerId.TunePower, 8);
            HotCombatEngine.ApplyPowerById(ref sNest, ref cNest, rules, scratch, 0, 0, HotPowerId.LullabyPower, 16);
            HotPiles.AddCard(ref sNest, MakeInst(3, 1), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sNest, MakeInst(4, 2, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Draw, 0);
            HotStepResult rNest = HotCombatEngine.Step(ref sNest, ref cNest, rules, scratch, HotAction.PlayCard(0, -1));
            Check(rNest.Executed && !rNest.NeedsChoice
                && sNest.Fool.MelodyResets == 1
                && sNest.Fool.MelodyStarted[2] == 0
                && HotCombatEngine.GetPowerAmountById(in sNest, rules, 0, HotPowerId.AimPower) == 8
                && sNest.Player.Block == 16,
                $"B3 nested LostLute+SteadyCadence mismatch: resets={sNest.Fool.MelodyResets}, aim={HotCombatEngine.GetPowerAmountById(in sNest, rules, 0, HotPowerId.AimPower)}, blk={sNest.Player.Block}.");
        }

        // C. HarmonicShield independent per-hit block gains synergize with StretchPower
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "HARMONIC_SHIELD", CardType.Skill, TargetType.Self, 1,
                    baseBlock: 5, upgradedBlock: 7, gainsBlock: true,
                    cardId: HotCustomCardId.HarmonicShield, domain: HotCardDomain.Fool,
                    varNames: ["Block", "CalculationBase", "CalculationExtra"],
                    baseVars: [5m, 1m, 1m], upgradedVars: [7m, 1m, 1m], var0Index: 1, var1Index: 0),
            ];
            HotPowerDef[] powers = [null!, MakeCatalogPower(1, HotPowerId.StretchPower)];
            HotRules rules = BuildRules(cards, powers);
            CombatHotState s = MakeState(enemyHp: 50);
            HotColdSidecar? cold = null;
            s.Fool.MelodyStarted[0] = 1;
            s.Fool.MelodyStarted[1] = 1; // 1 + 2 = 3 independent gains of (5 + 4 Stretch) = 27 Block
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.StretchPower, 4);
            HotPiles.AddCard(ref s, MakeInst(1, 1, cost: 1), HotPileKind.Hand, 0);
            HotStepResult r = HotCombatEngine.Step(ref s, ref cold, rules, scratch, HotAction.PlayCard(0, -1));
            Check(r.Executed && !r.NeedsChoice && s.Player.Block == 27
                && HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.StretchPower) == 0,
                $"C HarmonicShield+Stretch expected Block=27 and Stretch=0, got Block={s.Player.Block}.");
        }

        // D. UpgradeCard Exhaust keyword updates (LockedIn, SteadyCadence, Optimism) + Optimism(+) draw scaling
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "LOCKED_IN", CardType.Skill, TargetType.Self, 0, baseKeywords: HotCardKeywordMask.Exhaust,
                    cardId: HotCustomCardId.LockedIn, domain: HotCardDomain.Fool),
                MakeCard(2, "STEADY_CADENCE", CardType.Skill, TargetType.Self, 0, baseKeywords: HotCardKeywordMask.Exhaust,
                    cardId: HotCustomCardId.SteadyCadence, domain: HotCardDomain.Fool),
                MakeCard(3, "OPTIMISM", CardType.Skill, TargetType.Self, 1,
                    cardId: HotCustomCardId.Optimism, domain: HotCardDomain.Fool,
                    varNames: ["Cards"], baseVars: [1m], upgradedVars: [2m]),
                MakeCard(4, "SADNESS", CardType.Status, TargetType.None, -2,
                    cardId: HotCustomCardId.Sadness, domain: HotCardDomain.Status),
                MakeCard(5, "DUMMY", CardType.Skill, TargetType.Self, 0),
            ];
            HotRules rules = BuildRules(cards, [null!]);
            CombatHotState sUpg = MakeState(enemyHp: 50);
            HotPiles.AddCard(ref sUpg, MakeInst(1, 1, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sUpg, MakeInst(2, 2, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sUpg, MakeInst(3, 3, cost: 1, localKeywords: HotCardKeywordMask.Exhaust), HotPileKind.Hand, 2);
            HotCombatEngine.UpgradeCard(ref sUpg, rules, 0);
            HotCombatEngine.UpgradeCard(ref sUpg, rules, 1);
            HotCombatEngine.UpgradeCard(ref sUpg, rules, 2);
            Check((sUpg.Cards[0].LocalKeywordsMask & HotCardKeywordMask.Exhaust) == 0, "D LockedIn upgrade must remove Exhaust.");
            Check((sUpg.Cards[1].LocalKeywordsMask & HotCardKeywordMask.Exhaust) == 0, "D SteadyCadence upgrade must remove Exhaust.");
            Check((sUpg.Cards[2].LocalKeywordsMask & HotCardKeywordMask.Exhaust) != 0, "D Optimism upgrade must preserve external Exhaust.");

            for (byte upg = 0; upg <= 1; upg++)
            {
                CombatHotState sOpt = MakeState(enemyHp: 50);
                HotColdSidecar? cOpt = null;
                HotPiles.AddCard(ref sOpt, MakeInst(3, 1, cost: 1, upgradeLevel: upg), HotPileKind.Hand, 0);
                HotPiles.AddCard(ref sOpt, MakeInst(4, 2, cost: -2), HotPileKind.Hand, 1);
                HotPiles.AddCard(ref sOpt, MakeInst(4, 3, cost: -2), HotPileKind.Hand, 2);
                for (int i = 0; i < 5; i++)
                    HotPiles.AddCard(ref sOpt, MakeInst(5, (ushort)(10 + i)), HotPileKind.Draw, sOpt.DrawCount);
                HotStepResult rOpt = HotCombatEngine.Step(ref sOpt, ref cOpt, rules, scratch, HotAction.PlayCard(0, -1));
                int expectedDraw = upg == 0 ? 2 : 4;
                Check(rOpt.Executed && !rOpt.NeedsChoice && sOpt.ExhaustCount == 2 && sOpt.HandCount == expectedDraw,
                    $"D Optimism+{upg} expected draw={expectedDraw}, got hand={sOpt.HandCount}, exh={sOpt.ExhaustCount}.");
            }
        }

        // E. YahPower multi-trigger per turn on arrow dislodge + KiVersePower persists across turn end
        {
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.YahPower, HotPowerSpecialKind.Yah),
                MakeCatalogPower(2, HotPowerId.KiVersePower),
            ];
            HotRules rules = BuildRules([null!], powers);
            CombatHotState s = MakeState(enemyHp: 50);
            HotColdSidecar? cold = null;
            s.Energy = 0;
            s.ArrowCount = 2;
            s.Fool.Arrows[0] = 0x0021; // Away, impaled on enemySlot 0
            s.Fool.Arrows[1] = 0x0021;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.YahPower, 1);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.KiVersePower, 1);
            scratch.BeginAction(ReadOnlySpan<HotChoiceSelection>.Empty);
            HotFoolTarot.DislodgeAllArrows(ref s, ref cold, rules, scratch);
            Check(s.Energy == 2, $"E YahPower expected 2 Energy from 2 dislodged arrows in one turn, got {s.Energy}.");
            HotStepResult rEnd = HotCombatEngine.Step(ref s, ref cold, rules, scratch, HotAction.EndTurn());
            Check(rEnd.Executed && !rEnd.NeedsChoice
                && HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.KiVersePower) == 1,
                "E KiVersePower must persist across turn end.");
        }

        // F. ShowOffPower: persists across turn end, grows on MinionPower kill, excludes IllusionPower, removes on non-lethal shot
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "SHOW_OFF", CardType.Skill, TargetType.Self, 0,
                    cardId: HotCustomCardId.ShowOff, domain: HotCardDomain.Fool,
                    varNames: ["AimPower", "BaseAim", "ShowOffPower"],
                    baseVars: [5m, 5m, 3m], upgradedVars: [5m, 5m, 4m], var0Index: 0),
                MakeCard(2, "FOOLISH_SHOT", CardType.Attack, TargetType.AnyEnemy, 0,
                    baseDamage: 10, cardId: HotCustomCardId.FoolishShot, domain: HotCardDomain.Fool),
            ];
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.AimPower, HotPowerSpecialKind.Aim),
                MakeCatalogPower(2, HotPowerId.ShowOffPower, HotPowerSpecialKind.ShowOff),
                MakeCatalogPower(3, HotPowerId.ImpaledPower, HotPowerSpecialKind.Impaled),
                MakeCatalogPower(4, HotPowerId.MinionPower),
                MakeCatalogPower(5, HotPowerId.IllusionPower),
            ];
            HotRules rules = BuildRules(cards, powers, enemyCount: 2);

            CombatHotState SetupShowOff(int e0Hp, bool minion, bool illusion)
            {
                CombatHotState st = MakeState(enemyHp: 100, enemyCount: 2);
                HotColdSidecar? c = null;
                st.ArrowCount = 2;
                st.Enemies[0].Vital.CurrentHp = e0Hp;
                if (minion)
                    HotCombatEngine.ApplyPowerById(ref st, ref c, rules, scratch, 3, 3, HotPowerId.MinionPower, 1);
                if (illusion)
                    HotCombatEngine.ApplyPowerById(ref st, ref c, rules, scratch, 3, 3, HotPowerId.IllusionPower, 1);
                HotPiles.AddCard(ref st, MakeInst(1, 10, flags: HotCardFlags.HasDeckVersion), HotPileKind.Hand, 0);
                HotPiles.AddCard(ref st, MakeInst(2, 11), HotPileKind.Hand, 1);
                HotStepResult rPlay = HotCombatEngine.Step(ref st, ref c, rules, scratch, HotAction.PlayCard(0, -1));
                Check(rPlay.Executed && !rPlay.NeedsChoice
                    && HotCombatEngine.GetPowerAmountById(in st, rules, 0, HotPowerId.ShowOffPower) == 3,
                    "F ShowOff failed to apply ShowOffPower(3).");
                return st;
            }

            CombatHotState sTurn = SetupShowOff(100, minion: false, illusion: false);
            HotColdSidecar? cTurn = null;
            int roundBeforeF1 = sTurn.RoundNumber;
            int playerTurnBeforeF1 = sTurn.PlayerTurnNumber;
            HotStepResult rTurnF1 = HotCombatEngine.Step(ref sTurn, ref cTurn, rules, scratch, HotAction.EndTurn());
            Check(rTurnF1.Executed && !rTurnF1.NeedsChoice
                && sTurn.RoundNumber == roundBeforeF1 + 1
                && sTurn.PlayerTurnNumber == playerTurnBeforeF1 + 1
                && HotCombatEngine.GetPowerAmountById(in sTurn, rules, 0, HotPowerId.ShowOffPower) == 3,
                $"F1 ShowOffPower must persist across turn end when no arrow was shot (executed={rTurnF1.Executed}, needsChoice={rTurnF1.NeedsChoice}, round={roundBeforeF1}->{sTurn.RoundNumber}, turn={playerTurnBeforeF1}->{sTurn.PlayerTurnNumber}).");

            CombatHotState sMinion = SetupShowOff(10, minion: true, illusion: false);
            HotColdSidecar? cMinion = null;
            _ = HotCombatEngine.Step(ref sMinion, ref cMinion, rules, scratch, HotAction.PlayCard(0, 0));
            Check(sMinion.ShowOffRewards == 3
                && HotCombatEngine.GetPowerAmountById(in sMinion, rules, 0, HotPowerId.ShowOffPower) == 0,
                $"F2 ShowOffPower minion kill expected rewards=3 and power removed, got rewards={sMinion.ShowOffRewards}.");

            CombatHotState sIllusion = SetupShowOff(10, minion: true, illusion: true);
            HotColdSidecar? cIllusion = null;
            _ = HotCombatEngine.Step(ref sIllusion, ref cIllusion, rules, scratch, HotAction.PlayCard(0, 0));
            Check(sIllusion.ShowOffRewards == 0
                && HotCombatEngine.GetPowerAmountById(in sIllusion, rules, 0, HotPowerId.ShowOffPower) == 0,
                $"F3 ShowOffPower illusion kill must not grow and must be removed, got rewards={sIllusion.ShowOffRewards}.");

            CombatHotState sNonLethal = SetupShowOff(100, minion: false, illusion: false);
            HotColdSidecar? cNonLethal = null;
            _ = HotCombatEngine.Step(ref sNonLethal, ref cNonLethal, rules, scratch, HotAction.PlayCard(0, 0));
            Check(sNonLethal.ShowOffRewards == 0
                && HotCombatEngine.GetPowerAmountById(in sNonLethal, rules, 0, HotPowerId.ShowOffPower) == 0,
                "F4 ShowOffPower must be removed in AfterAttack after a non-lethal shot.");
        }

        // G. DislikeYouPower: ignores non-arrow attacks, persists across turn end, locks single-target FromArrow, removed on RainShot primary hit
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, baseDamage: 10),
                MakeCard(2, "FOOLISH_SHOT", CardType.Attack, TargetType.AnyEnemy, 0,
                    baseDamage: 10, cardId: HotCustomCardId.FoolishShot, domain: HotCardDomain.Fool),
                MakeCard(3, "RAIN_SHOT", CardType.Attack, TargetType.AnyEnemy, 0,
                    baseDamage: 10, cardId: HotCustomCardId.RainShot, domain: HotCardDomain.Fool),
            ];
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.DislikeYouPower),
                MakeCatalogPower(2, HotPowerId.ImpaledPower, HotPowerSpecialKind.Impaled),
            ];
            HotRules rules = BuildRules(cards, powers, enemyCount: 2);
            CombatHotState baseDislike = MakeState(enemyHp: 100, enemyCount: 2);
            HotColdSidecar? baseCold = null;
            baseDislike.ArrowCount = 2;
            HotCombatEngine.ApplyPowerById(ref baseDislike, ref baseCold, rules, scratch, 3, 0, HotPowerId.DislikeYouPower, 50);
            HotCombatEngine.ApplyPowerById(ref baseDislike, ref baseCold, rules, scratch, 4, 0, HotPowerId.DislikeYouPower, 50);

            CombatHotState sMelee = baseDislike;
            HotColdSidecar? cMelee = null;
            scratch.BeginAction(ReadOnlySpan<HotChoiceSelection>.Empty);
            HotCombatEngine.ExecuteDealerSingleTargetAttack(ref sMelee, ref cMelee, rules, scratch, 0, -1, 1, 0, 10, 1, powered: true);
            Check(sMelee.Enemies[0].Vital.CurrentHp == 90
                && HotCombatEngine.GetPowerAmountById(in sMelee, rules, 3, HotPowerId.DislikeYouPower) == 50,
                "G1 DislikeYouPower must ignore and survive non-arrow attacks.");

            int roundBeforeG2 = sMelee.RoundNumber;
            int playerTurnBeforeG2 = sMelee.PlayerTurnNumber;
            HotStepResult rTurnG2 = HotCombatEngine.Step(ref sMelee, ref cMelee, rules, scratch, HotAction.EndTurn());
            Check(rTurnG2.Executed && !rTurnG2.NeedsChoice
                && sMelee.RoundNumber == roundBeforeG2 + 1
                && sMelee.PlayerTurnNumber == playerTurnBeforeG2 + 1
                && HotCombatEngine.GetPowerAmountById(in sMelee, rules, 3, HotPowerId.DislikeYouPower) == 50,
                $"G2 DislikeYouPower must persist across turn end (executed={rTurnG2.Executed}, needsChoice={rTurnG2.NeedsChoice}, round={roundBeforeG2}->{sMelee.RoundNumber}, turn={playerTurnBeforeG2}->{sMelee.PlayerTurnNumber}).");

            CombatHotState sArrow = baseDislike;
            HotColdSidecar? cArrow = null;
            HotPiles.AddCard(ref sArrow, MakeInst(2, 1), HotPileKind.Hand, 0);
            _ = HotCombatEngine.Step(ref sArrow, ref cArrow, rules, scratch, HotAction.PlayCard(0, 0));
            Check(sArrow.Enemies[0].Vital.CurrentHp == 85
                && HotCombatEngine.GetPowerAmountById(in sArrow, rules, 3, HotPowerId.DislikeYouPower) == 0
                && HotCombatEngine.GetPowerAmountById(in sArrow, rules, 4, HotPowerId.DislikeYouPower) == 50,
                $"G3 single-target FromArrow mismatch: hp0={sArrow.Enemies[0].Vital.CurrentHp}.");

            CombatHotState sRain = baseDislike;
            HotColdSidecar? cRain = null;
            HotPiles.AddCard(ref sRain, MakeInst(3, 2), HotPileKind.Hand, 0);
            _ = HotCombatEngine.Step(ref sRain, ref cRain, rules, scratch, HotAction.PlayCard(0, 0));
            Check(sRain.Enemies[0].Vital.CurrentHp == 85
                && HotCombatEngine.GetPowerAmountById(in sRain, rules, 3, HotPowerId.DislikeYouPower) == 0
                && HotCombatEngine.GetPowerAmountById(in sRain, rules, 4, HotPowerId.DislikeYouPower) == 50,
                $"G4 RainShot primary target DislikeYouPower mismatch: hp0={sRain.Enemies[0].Vital.CurrentHp}.");
        }

        // H. CompostPower: triggers on Osty, Wuppy, and enemy death; skipped when ShouldDie prevents death (LizardTail)
        {
            HotPowerDef[] powers = [null!, MakeCatalogPower(1, HotPowerId.CompostPower)];
            HotRules rules = BuildRules([null!], powers, activeRelicIds: [HotRelicId.LizardTail], enemyCount: 2);
            CombatHotState s = MakeState(enemyHp: 100, enemyCount: 2, relicStateCount: 1);
            HotColdSidecar? cold = null;
            s.Energy = 0;
            s.CombatFlags |= HotCombatFlags.HasOsty | HotCombatFlags.HasWuppy;
            s.Osty = new HotCreature { CurrentHp = 5, MaxHp = 5, Flags = HotCreatureFlags.Alive, SlotIdx = 1 };
            s.Wuppy = new HotCreature { CurrentHp = 5, MaxHp = 5, Flags = HotCreatureFlags.Alive, SlotIdx = 2 };
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.CompostPower, 2);

            scratch.BeginAction(ReadOnlySpan<HotChoiceSelection>.Empty);
            HotCombatEngine.KillCreature(ref s, ref cold, rules, scratch, targetSlot: 1);
            Check(s.Energy == 2, $"H Osty death expected Energy=2, got {s.Energy}.");
            HotCombatEngine.KillCreature(ref s, ref cold, rules, scratch, targetSlot: 2);
            Check(s.Energy == 4, $"H Wuppy death expected Energy=4, got {s.Energy}.");
            HotCombatEngine.KillCreature(ref s, ref cold, rules, scratch, targetSlot: 3);
            Check(s.Energy == 6, $"H enemy death expected Energy=6, got {s.Energy}.");
            HotCombatEngine.KillCreature(ref s, ref cold, rules, scratch, targetSlot: 0);
            Check((s.Player.Flags & HotCreatureFlags.Alive) != 0 && s.Energy == 6,
                $"H prevented player death (LizardTail) must not grant Compost energy, got alive={(s.Player.Flags & HotCreatureFlags.Alive) != 0}, energy={s.Energy}.");
        }

        // I. Fear bytecode: Skill applying Vulnerable only (no Attack op / 0 damage)
        {
            List<HotCardEffectOp> ops = [];
            HotCardCatalog.CompileCardBytecode(HotCustomCardId.Fear, 1, static id => id == HotPowerId.VulnerablePower ? (ushort)1 : (ushort)0,
                ops, out int opStart, out byte opCount, out HotCustomCardId customId);
            Check(customId == HotCustomCardId.None && opCount == 1 && ops[opStart].Op == HotCardOpKind.ApplyPowerTarget,
                $"I Fear bytecode expected single ApplyPowerTarget op, got count={opCount}, custom={customId}.");
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "FEAR", CardType.Skill, TargetType.AnyEnemy, 1, baseDamage: 7, baseMagic: 2, upgradedMagic: 3,
                    cardId: HotCustomCardId.Fear, customCardId: customId, domain: HotCardDomain.Necrobinder,
                    opStart: opStart, opCount: opCount),
            ];
            HotPowerDef[] powers = [null!, MakeCatalogPower(1, HotPowerId.VulnerablePower)];
            HotRules rules = BuildRules(cards, powers, effectOps: ops.ToArray());
            CombatHotState s = MakeState(enemyHp: 50);
            HotColdSidecar? cold = null;
            HotPiles.AddCard(ref s, MakeInst(1, 1, cost: 1), HotPileKind.Hand, 0);
            HotStepResult r = HotCombatEngine.Step(ref s, ref cold, rules, scratch, HotAction.PlayCard(0, 0));
            Check(r.Executed && !r.NeedsChoice && s.Enemies[0].Vital.CurrentHp == 50
                && HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.VulnerablePower) == 2,
                $"I Fear expected HP=50 and Vulnerable=2, got HP={s.Enemies[0].Vital.CurrentHp}, vuln={HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.VulnerablePower)}.");
        }

        // J. SuckPower: pet-only damage grants 0 Strength; overflow into player body grants Strength
        {
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.SuckPower),
                MakeCatalogPower(2, HotPowerId.StrengthPower),
            ];
            HotMonsterMachine attacker = new()
            {
                MonsterDefId = 1,
                MonsterEntry = "SYNTH_SUCKER",
                InitialNode = 0,
                Nodes = [MakeLinearMoveNode(0, "CHOMP_MOVE", damage: 8, repeats: 1, nextNode: 0)],
                NodeById = new Dictionary<string, short>(StringComparer.Ordinal) { ["CHOMP_MOVE"] = 0 },
            };
            HotRules rules = BuildRules([null!], powers, machines: [attacker]);

            CombatHotState sPetOnly = MakeState(enemyHp: 50);
            HotColdSidecar? cPetOnly = null;
            sPetOnly.CombatFlags |= HotCombatFlags.HasOsty;
            sPetOnly.Osty = new HotCreature { CurrentHp = 10, MaxHp = 10, Flags = HotCreatureFlags.Alive, SlotIdx = 1 };
            HotCombatEngine.ApplyPowerById(ref sPetOnly, ref cPetOnly, rules, scratch, 3, 3, HotPowerId.SuckPower, 2);
            _ = HotCombatEngine.StepEndTurnBeforePlayerStart(ref sPetOnly, ref cPetOnly, rules, scratch);
            Check(sPetOnly.Osty.CurrentHp == 2 && sPetOnly.Player.CurrentHp == 80
                && HotCombatEngine.GetPowerAmountById(in sPetOnly, rules, 3, HotPowerId.StrengthPower) == 0,
                $"J1 SuckPower pet-only hit must grant 0 Strength, got str={HotCombatEngine.GetPowerAmountById(in sPetOnly, rules, 3, HotPowerId.StrengthPower)}.");

            CombatHotState sOverflow = MakeState(enemyHp: 50);
            HotColdSidecar? cOverflow = null;
            sOverflow.CombatFlags |= HotCombatFlags.HasOsty;
            sOverflow.Osty = new HotCreature { CurrentHp = 5, MaxHp = 5, Flags = HotCreatureFlags.Alive, SlotIdx = 1 };
            HotCombatEngine.ApplyPowerById(ref sOverflow, ref cOverflow, rules, scratch, 3, 3, HotPowerId.SuckPower, 2);
            _ = HotCombatEngine.StepEndTurnBeforePlayerStart(ref sOverflow, ref cOverflow, rules, scratch);
            Check((sOverflow.Osty.Flags & HotCreatureFlags.Alive) == 0 && sOverflow.Player.CurrentHp == 77
                && HotCombatEngine.GetPowerAmountById(in sOverflow, rules, 3, HotPowerId.StrengthPower) == 2,
                $"J2 SuckPower pet overflow expected player HP=77 and Strength=2, got HP={sOverflow.Player.CurrentHp}, str={HotCombatEngine.GetPowerAmountById(in sOverflow, rules, 3, HotPowerId.StrengthPower)}.");
        }

        // K. DealDamage recomputes damage preview after BeforeDamageReceived (Thorns kills impaled enemy -> Twine +4 Block absorbs hit)
        {
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.ThornsPower),
                MakeCatalogPower(2, HotPowerId.ImpaledPower, HotPowerSpecialKind.Impaled),
            ];
            HotRules rules = BuildRules([null!], powers, activeRelicIds: [HotRelicId.Twine], enemyCount: 2);
            CombatHotState s = MakeState(enemyHp: 100, enemyCount: 2);
            HotColdSidecar? cold = null;
            s.Enemies[0].Vital.CurrentHp = 5;
            s.ArrowCount = 1;
            s.Fool.Arrows[0] = 0x0021; // Away, impaled on enemySlot 0
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 0, HotPowerId.ThornsPower, 5);
            s.Powers[s.PowerCount++] = new HotPower
            {
                OwnerSlot = 3,
                ApplierSlot = 0,
                PowerDefId = rules.GetPowerDefId(HotPowerId.ImpaledPower),
                Amount = 1,
                Aux0 = 3,
                Aux1 = 0,
            };
            s.ActiveHookMask = HotCombatEngine.RecomputeActiveHookMask(in s, rules);
            scratch.BeginAction(ReadOnlySpan<HotChoiceSelection>.Empty);
            int unblocked = HotCombatEngine.DealDamage(ref s, ref cold, rules, scratch, dealerSlot: 3, targetSlot: 0, baseDamage: 10, isPoweredAttack: true);
            Check(unblocked == 6 && s.Player.Block == 0 && s.Player.CurrentHp == 74,
                $"K BeforeDamageReceived recompute expected unblocked=6, Block=0, HP=74, got unblocked={unblocked}, Block={s.Player.Block}, HP={s.Player.CurrentHp}.");
        }

        // L. TaintedPower survives enemy turn end and clears on owner's BeforeSideTurnStart (including extra turn)
        {
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.TaintedPower),
                MakeCatalogPower(2, HotPowerId.ExtraTurnPower),
            ];
            HotRules rules = BuildRules([null!], powers);
            CombatHotState s = MakeState(enemyHp: 50);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 0, 3, HotPowerId.TaintedPower, 3);
            _ = HotCombatEngine.StepEndTurnBeforePlayerStart(ref s, ref cold, rules, scratch);
            Check(HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.TaintedPower) == 3,
                "L1 TaintedPower must survive enemy turn end until owner's BeforeSideTurnStart.");
            _ = HotCombatEngine.StepStartPlayerTurn(ref s, ref cold, rules, scratch);
            Check(HotCombatEngine.GetPowerAmountById(in s, rules, 0, HotPowerId.TaintedPower) == 0,
                "L1 TaintedPower must clear at owner's BeforeSideTurnStart.");

            CombatHotState sExtra = MakeState(enemyHp: 50);
            HotColdSidecar? cExtra = null;
            HotCombatEngine.ApplyPowerById(ref sExtra, ref cExtra, rules, scratch, 0, 3, HotPowerId.TaintedPower, 3);
            HotCombatEngine.ApplyPowerById(ref sExtra, ref cExtra, rules, scratch, 0, 0, HotPowerId.ExtraTurnPower, 1);
            _ = HotCombatEngine.Step(ref sExtra, ref cExtra, rules, scratch, HotAction.EndTurn());
            Check(HotCombatEngine.GetPowerAmountById(in sExtra, rules, 0, HotPowerId.TaintedPower) == 0,
                "L2 TaintedPower must clear at extra-turn owner BeforeSideTurnStart.");
        }

        // M. KillCreature prevented-death (WaterfallGiant SteamEruptionPower) immediately clears death-removable powers while attacking
        {
            HotPowerDef[] powers =
            [
                null!,
                MakeCatalogPower(1, HotPowerId.SteamEruptionPower),
                MakeCatalogPower(2, HotPowerId.StrengthPower),
            ];
            HotMonsterDef wfDef = new()
            {
                DefId = 1,
                MonsterId = HotMonsterId.WaterfallGiant,
                Entry = "WATERFALL_GIANT",
                TypeName = "WaterfallGiant",
                StateKind = HotMonsterStateKind.None,
                MachineIndex = 0,
            };
            HotMonsterMachine wfMachine = new()
            {
                MonsterDefId = 1,
                MonsterEntry = "WATERFALL_GIANT",
                InitialNode = 0,
                Nodes =
                [
                    MakeLinearMoveNode(0, "IDLE_MOVE", damage: 0, repeats: 0, nextNode: 0),
                    MakeLinearMoveNode(1, "ABOUT_TO_BLOW_MOVE", damage: 0, repeats: 0, nextNode: 1),
                ],
                NodeById = new Dictionary<string, short>(StringComparer.Ordinal)
                {
                    ["IDLE_MOVE"] = 0,
                    ["ABOUT_TO_BLOW_MOVE"] = 1,
                },
            };
            HotRules rules = BuildRules([null!], powers, monsters: [null!, wfDef], machines: [wfMachine]);
            CombatHotState s = MakeState(enemyHp: 10);
            HotColdSidecar? cold = null;
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 3, 3, HotPowerId.SteamEruptionPower, 1);
            HotCombatEngine.ApplyPowerById(ref s, ref cold, rules, scratch, 3, 3, HotPowerId.StrengthPower, 4);
            scratch.BeginAction(ReadOnlySpan<HotChoiceSelection>.Empty);
            HotCombatEngine.HotAttackCommandScope atkScope = HotCombatEngine.EnterAttackCommand(scratch, dealerSlot: 3);
            try
            {
                HotCombatEngine.KillCreature(ref s, ref cold, rules, scratch, targetSlot: 3);
                Check((s.Enemies[0].Vital.Flags & HotCreatureFlags.Alive) != 0,
                    "M WaterfallGiant SteamEruptionPower should revive enemy to Alive.");
                Check(HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.StrengthPower) == 0,
                    "M prevented-death KillCreature must remove StrengthPower immediately without deferring until ExitAttackCommand.");
                Check(HotCombatEngine.GetPowerAmountById(in s, rules, 3, HotPowerId.SteamEruptionPower) == 1,
                    "M SteamEruptionPower itself must remain after prevented-death cleanup.");
            }
            finally
            {
                HotCombatEngine.ExitAttackCommand(ref s, rules, scratch, in atkScope);
            }
        }

        // N. SculptingStrike+ picks 2 non-local-Ethereal cards (auto-apply when <= 2, choice pause when > 2)
        {
            HotCardDef[] cards =
            [
                null!,
                MakeCard(1, "SCULPTING_STRIKE", CardType.Attack, TargetType.AnyEnemy, 1,
                    baseDamage: 9, upgradedDamage: 12,
                    cardId: HotCustomCardId.SculptingStrike, domain: HotCardDomain.Necrobinder,
                    varNames: ["Cards"], baseVars: [1m], upgradedVars: [2m]),
                MakeCard(2, "DUMMY", CardType.Skill, TargetType.Self, 0),
            ];
            HotRules rules = BuildRules(cards, [null!]);

            CombatHotState sAuto = MakeState(enemyHp: 50);
            HotColdSidecar? cAuto = null;
            HotPiles.AddCard(ref sAuto, MakeInst(1, 1, cost: 1, upgradeLevel: 1), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sAuto, MakeInst(2, 2), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sAuto, MakeInst(2, 3), HotPileKind.Hand, 2);
            HotStepResult rAuto = HotCombatEngine.Step(ref sAuto, ref cAuto, rules, scratch, HotAction.PlayCard(0, 0));
            Check(rAuto.Executed && !rAuto.NeedsChoice && sAuto.HandCount == 2
                && (sAuto.Cards[0].LocalKeywordsMask & HotCardKeywordMask.Ethereal) != 0
                && (sAuto.Cards[1].LocalKeywordsMask & HotCardKeywordMask.Ethereal) != 0,
                "N1 SculptingStrike+ with 2 eligible cards must auto-apply Ethereal to both.");

            CombatHotState sPickInit = MakeState(enemyHp: 50);
            HotPiles.AddCard(ref sPickInit, MakeInst(1, 1, cost: 1, upgradeLevel: 1), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sPickInit, MakeInst(2, 2, cost: 0), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sPickInit, MakeInst(2, 3, cost: 1), HotPileKind.Hand, 2);
            HotPiles.AddCard(ref sPickInit, MakeInst(2, 4, cost: 2), HotPileKind.Hand, 3);
            HotPiles.AddCard(ref sPickInit, MakeInst(2, 5, cost: 0, localKeywords: HotCardKeywordMask.Ethereal), HotPileKind.Hand, 4);

            static int CollectOptionUidMask(ReadOnlySpan<HotChoiceSelection> opts)
            {
                int mask = 0;
                for (int i = 0; i < opts.Length; i++)
                {
                    Check(opts[i].Kind == HotChoiceKind.HandCard && opts[i].CardUidOrIndex < 16,
                        $"N2 SculptingStrike+ unexpected option kind={opts[i].Kind}, uid={opts[i].CardUidOrIndex}.");
                    mask |= 1 << opts[i].CardUidOrIndex;
                }
                return mask;
            }

            HotChoiceSelection[] pickOpts = new HotChoiceSelection[8];
            CombatHotState sPick1 = sPickInit;
            HotColdSidecar? cPick1 = null;
            HotStepResult rPick1 = HotCombatEngine.Step(ref sPick1, ref cPick1, rules, scratch, HotAction.PlayCard(0, 0));
            Check(rPick1.NeedsChoice && scratch.PendingChoiceKind == HotChoiceKind.HandCard
                && scratch.PendingChoiceIntent == HotChoiceIntent.MakeEthereal,
                $"N2 SculptingStrike+ pick 1 expected MakeEthereal HandCard choice, got needs={rPick1.NeedsChoice}, kind={scratch.PendingChoiceKind}, intent={scratch.PendingChoiceIntent}.");
            int optCount1 = HotCombatEngine.EnumerateChoiceOptions(in sPick1, cPick1, rules, scratch, pickOpts);
            int optMask1 = CollectOptionUidMask(pickOpts.AsSpan(0, optCount1));
            const int expectedPick1Mask = (1 << 2) | (1 << 3) | (1 << 4);
            Check(optCount1 == 3 && optMask1 == expectedPick1Mask,
                $"N2 SculptingStrike+ pick 1 must offer only non-local-Ethereal uids {{2,3,4}}, got count={optCount1}, mask=0x{optMask1:X}.");

            HotChoiceSelection pick1 = new(HotChoiceKind.HandCard, 2, 2);
            CombatHotState sPick2 = sPickInit;
            HotColdSidecar? cPick2 = null;
            HotStepResult rPick2 = HotCombatEngine.Step(ref sPick2, ref cPick2, rules, scratch, HotAction.PlayCard(0, 0), [pick1]);
            Check(rPick2.NeedsChoice && scratch.PendingChoiceKind == HotChoiceKind.HandCard
                && scratch.PendingChoiceIntent == HotChoiceIntent.MakeEthereal,
                $"N2 SculptingStrike+ pick 2 expected MakeEthereal HandCard choice, got needs={rPick2.NeedsChoice}, kind={scratch.PendingChoiceKind}, intent={scratch.PendingChoiceIntent}.");
            int optCount2 = HotCombatEngine.EnumerateChoiceOptions(in sPick2, cPick2, rules, scratch, pickOpts);
            int optMask2 = CollectOptionUidMask(pickOpts.AsSpan(0, optCount2));
            const int expectedPick2Mask = (1 << 3) | (1 << 4);
            Check(optCount2 == 2 && optMask2 == expectedPick2Mask,
                $"N2 SculptingStrike+ pick 2 must exclude picked uid 2 and local-Ethereal uid 5, got count={optCount2}, mask=0x{optMask2:X}.");

            HotChoiceSelection pick2 = new(HotChoiceKind.HandCard, 4, 2);
            CombatHotState sPickDone = sPickInit;
            HotColdSidecar? cPickDone = null;
            HotStepResult rPickDone = HotCombatEngine.Step(ref sPickDone, ref cPickDone, rules, scratch, HotAction.PlayCard(0, 0), [pick1, pick2]);
            Check(rPickDone.Executed && !rPickDone.NeedsChoice && sPickDone.HandCount == 4,
                $"N2 SculptingStrike+ replay expected completion with 4 hand cards, got executed={rPickDone.Executed}, needs={rPickDone.NeedsChoice}, hand={sPickDone.HandCount}.");
            int pickHandStart = HotPiles.ZoneStart(in sPickDone, HotPileKind.Hand);
            int seenUidMask = 0;
            int etherealUidMask = 0;
            for (int i = 0; i < sPickDone.HandCount; i++)
            {
                ref readonly HotCard handCard = ref sPickDone.Cards[pickHandStart + i];
                Check(handCard.CardUid is >= 2 and <= 5,
                    $"N2 SculptingStrike+ unexpected hand card uid={handCard.CardUid}.");
                int uidBit = 1 << handCard.CardUid;
                seenUidMask |= uidBit;
                if ((handCard.LocalKeywordsMask & HotCardKeywordMask.Ethereal) != 0)
                    etherealUidMask |= uidBit;
            }
            const int expectedFinalHandMask = (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5);
            const int expectedFinalEtherealMask = (1 << 2) | (1 << 4) | (1 << 5);
            Check(seenUidMask == expectedFinalHandMask && etherealUidMask == expectedFinalEtherealMask,
                $"N2 SculptingStrike+ final hand Ethereal mismatch: seen=0x{seenUidMask:X}, ethereal=0x{etherealUidMask:X}.");

            PlanAction MaterializeSculptingPlay(CombatHotState rootState, HotChoiceSelection[] picks)
            {
                HotRootBundle bundle = new(rules, rootState, null);
                CombatRootSnapshot root = CombatRootSnapshot.CreateSyntheticForTest(bundle);
                BattleDamageSnapshot zeroDmg = new(0, 0, 0, []);
                SearchPolicySnapshot policy = new(
                    Profile: SolverSearchProfile.Default,
                    PotionPolicy: SolverPotionPolicy.Disabled,
                    PotionStrategy: new PotionStrategySnapshot(SolverPotionPolicy.Disabled, []),
                    DetailedDiagnostics: false,
                    VerifyIncrementalSearch: false,
                    FixedBudget: false,
                    MeasurePhasePerformance: false,
                    MaxDegreeOfParallelism: 1,
                    BudgetOverrideMilliseconds: 10_000,
                    IncludeTurnSetup: false,
                    TheftPolicy: null,
                    ActTransitionBossHpStrategy: BossHpStrategy.MinimizeHpLoss,
                    FinalBossHpStrategy: BossHpStrategy.MinimizeHpLoss,
                    AcceptableBattleHpLoss: 0,
                    Diagnostics: new SearchDiagnosticsSink(static _ => { }, static _ => { }));
                short[] potionCosts = HotPotionPolicy.BuildRootSlotCosts(root, in rootState, rules);
                HotSearchPolicy hotPolicy = new(root, zeroDmg, policy, rules, in rootState, potionCosts);
                HotRouteKey key = default;
                HotMaterializeMetrics metrics = default;
                SolverResult mat = HotPlanMaterializer.MaterializeFromSteps(
                    root,
                    SolverDisplayNames.CreateEmptyForTest(),
                    zeroDmg,
                    policy,
                    bundle,
                    in hotPolicy,
                    potionCosts,
                    [HotAction.PlayCard(0, 0)],
                    [picks],
                    in key,
                    in metrics);
                Check(mat.BestNode.Actions.Count == 1,
                    $"N3 SculptingStrike materialization expected 1 action, got {mat.BestNode.Actions.Count}.");
                return mat.BestNode.Actions[0];
            }

            // N3. SculptingStrike+ with 1 excluded local-Ethereal card + 3 duplicate eligible hand cards merges into one 2-card PlanCardChoice.
            CombatHotState sMatPlus = MakeState(enemyHp: 50);
            HotPiles.AddCard(ref sMatPlus, MakeInst(1, 1, cost: 1, upgradeLevel: 1), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sMatPlus, MakeInst(2, 2, cost: 0, localKeywords: HotCardKeywordMask.Ethereal), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sMatPlus, MakeInst(2, 3, cost: 0), HotPileKind.Hand, 2);
            HotPiles.AddCard(ref sMatPlus, MakeInst(2, 4, cost: 0), HotPileKind.Hand, 3);
            HotPiles.AddCard(ref sMatPlus, MakeInst(2, 5, cost: 0), HotPileKind.Hand, 4);
            HotColdSidecar? cMatPlus = null;
            HotStatePacker.CanonicalizeForPack(ref sMatPlus, ref cMatPlus);
            HotParallelExpander.AssignDeterministicCardUids(ref sMatPlus);
            PlanAction actPlus = MaterializeSculptingPlay(sMatPlus,
            [
                new(HotChoiceKind.HandCard, sMatPlus.Cards[2].CardUid, 2),
                new(HotChoiceKind.HandCard, sMatPlus.Cards[4].CardUid, 2),
            ]);
            Check(actPlus.Choice is { } plusChoice
                && plusChoice.SourceId == "SCULPTING_STRIKE"
                && plusChoice.Effect == PlanChoiceEffect.ApplyEthereal
                && plusChoice.ContextId == HotPlanMaterializer.RequiresSurfaceContextId
                && plusChoice.Cards.Count == 2
                && plusChoice.Cards[0].CardId == "DUMMY"
                && plusChoice.Cards[1].CardId == "DUMMY"
                && plusChoice.Cards[0].OptionOccurrence == 0
                && plusChoice.Cards[1].OptionOccurrence == 2
                && actPlus.NestedChoices is null or { Count: 0 },
                $"N3 SculptingStrike+ must materialize as one 2-card ApplyEthereal choice with distinct option occurrences (0,2), got source={actPlus.Choice?.SourceId}, effect={actPlus.Choice?.Effect}, ctx={actPlus.Choice?.ContextId}, cards={actPlus.Choice?.Cards.Count}, occ=({(actPlus.Choice?.Cards.Count > 0 ? actPlus.Choice.Cards[0].OptionOccurrence : -1)},{(actPlus.Choice?.Cards.Count > 1 ? actPlus.Choice.Cards[1].OptionOccurrence : -1)}), nested={actPlus.NestedChoices?.Count ?? 0}.");

            // N4. Unupgraded SculptingStrike emits a single 1-card PlanCardChoice.
            CombatHotState sMatBase = MakeState(enemyHp: 50);
            HotPiles.AddCard(ref sMatBase, MakeInst(1, 1, cost: 1, upgradeLevel: 0), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sMatBase, MakeInst(2, 2, cost: 0, localKeywords: HotCardKeywordMask.Ethereal), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sMatBase, MakeInst(2, 3, cost: 0), HotPileKind.Hand, 2);
            HotPiles.AddCard(ref sMatBase, MakeInst(2, 4, cost: 0), HotPileKind.Hand, 3);
            HotPiles.AddCard(ref sMatBase, MakeInst(2, 5, cost: 0), HotPileKind.Hand, 4);
            HotColdSidecar? cMatBase = null;
            HotStatePacker.CanonicalizeForPack(ref sMatBase, ref cMatBase);
            HotParallelExpander.AssignDeterministicCardUids(ref sMatBase);
            PlanAction actBase = MaterializeSculptingPlay(sMatBase,
            [
                new(HotChoiceKind.HandCard, sMatBase.Cards[3].CardUid, 2),
            ]);
            Check(actBase.Choice is { } baseChoice
                && baseChoice.SourceId == "SCULPTING_STRIKE"
                && baseChoice.Effect == PlanChoiceEffect.ApplyEthereal
                && baseChoice.ContextId == HotPlanMaterializer.RequiresSurfaceContextId
                && baseChoice.Cards.Count == 1
                && baseChoice.Cards[0].OptionOccurrence == 1
                && actBase.NestedChoices is null or { Count: 0 },
                $"N4 SculptingStrike unupgraded must materialize as one 1-card ApplyEthereal choice (occ=1), got source={actBase.Choice?.SourceId}, cards={actBase.Choice?.Cards.Count}, ctx={actBase.Choice?.ContextId}, nested={actBase.NestedChoices?.Count ?? 0}.");

            // N5. SculptingStrike+ with <= 2 eligible hand cards (plus 1 excluded local-Ethereal card) auto-applies with no materialized choice.
            CombatHotState sMatAuto = MakeState(enemyHp: 50);
            HotPiles.AddCard(ref sMatAuto, MakeInst(1, 1, cost: 1, upgradeLevel: 1), HotPileKind.Hand, 0);
            HotPiles.AddCard(ref sMatAuto, MakeInst(2, 2, cost: 0, localKeywords: HotCardKeywordMask.Ethereal), HotPileKind.Hand, 1);
            HotPiles.AddCard(ref sMatAuto, MakeInst(2, 3, cost: 0), HotPileKind.Hand, 2);
            HotPiles.AddCard(ref sMatAuto, MakeInst(2, 4, cost: 0), HotPileKind.Hand, 3);
            HotColdSidecar? cMatAuto = null;
            HotStatePacker.CanonicalizeForPack(ref sMatAuto, ref cMatAuto);
            HotParallelExpander.AssignDeterministicCardUids(ref sMatAuto);
            PlanAction actAuto = MaterializeSculptingPlay(sMatAuto, []);
            Check(actAuto.Choice is null && actAuto.NestedChoices is null or { Count: 0 },
                $"N5 SculptingStrike+ with 2 eligible cards must materialize with null Choice and empty NestedChoices, got choice={actAuto.Choice?.SourceId}, nested={actAuto.NestedChoices?.Count ?? 0}.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

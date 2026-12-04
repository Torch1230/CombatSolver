using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotKernel;

/// <summary>
/// Compact 1-byte per-node dynamic subtree reachability hazard bitmask.
/// Fits inside existing alignment padding on <see cref="CombatSolver.HotSearch.HotSearchNode"/> (0 B size growth)
/// and requires zero heap allocations on the hot path.
/// </summary>
[Flags]
internal enum HotSubtreeHazardFlags : byte
{
    None = 0,
    /// <summary>
    /// Reachable non-potion, non-death-save in-combat player heal or MaxHP gain
    /// (live card/power/relic, or a generator whose filtered pool transitive closure can produce one).
    /// </summary>
    NonPotionHealOrMaxHp = 1 << 0,
    /// <summary>
    /// Reachable non-Sozu potion generation (e.g. <c>Alchemize</c>, or a generator whose filtered pool
    /// transitive closure can produce one).
    /// </summary>
    PotionGeneration = 1 << 1,
    /// <summary>
    /// Reachable unmapped or empty-pool unknown card generation whose output cannot be bounded.
    /// </summary>
    UnknownGeneration = 1 << 2,
    /// <summary>
    /// Reachable out-of-combat growth source (<c>CombatHotState.Growth[0..10]</c>) when
    /// <c>!IgnoreLongTermRewards</c>, including deck-version cards (<c>GeneticAlgorithm</c>,
    /// <c>TheScythe</c>, <c>ShowOff</c>, <c>Goopy</c>), non-deck-checked growth cards
    /// (<c>HandOfGreed</c>, <c>TheHunt</c>, <c>Feed</c>, <c>Royalties</c>, <c>Alchemize</c>,
    /// <c>ForbiddenGrimoire</c>, <c>MadScience</c>), active <c>ShowOffPower</c>, or a generator
    /// whose filtered pool closure can produce a non-deck-checked growth card.
    /// </summary>
    GrowthUpside = 1 << 3,
    /// <summary>
    /// Active or reachable <see cref="HotHookMask.ModifyHealAmount"/> hook that can amplify paid heal potions.
    /// </summary>
    ModifyHealHook = 1 << 4,
    /// <summary>
    /// Live <see cref="HotPowerId.RegenPower"/> stacks on the player (P0-2 guard).
    /// </summary>
    ActiveRegenPower = 1 << 5,
    /// <summary>
    /// Live combat-generated potion currently sitting in the belt (<c>CombatGeneratedPotionMask != 0</c>, P0-3 guard).
    /// </summary>
    LiveCombatGeneratedPotion = 1 << 6,
    /// <summary>
    /// Marker bit indicating <see cref="HotSubtreeReachability.ScanStateHazards"/> was executed on the node.
    /// When unset (e.g. synthetic unit tests or fast clean-root nodes), callers fall back to root-level gates.
    /// </summary>
    Scanned = 1 << 7,

    /// <summary>
    /// Any hazard bit that prevents a finite clean-victory upper bound on the ZeroPaid (and Paid) track.
    /// </summary>
    BlocksZeroPaidBound = NonPotionHealOrMaxHp
        | PotionGeneration
        | UnknownGeneration
        | GrowthUpside
        | ActiveRegenPower
        | LiveCombatGeneratedPotion,
}

/// <summary>
/// Precomputed per-entity static + transitive-closure capability bits frozen once per <see cref="HotRules"/>.
/// </summary>
[Flags]
internal enum HotEntityCapabilityFlags : byte
{
    None = 0,
    HealOrMaxHp = 1 << 0,
    PotionGen = 1 << 1,
    UnknownGen = 1 << 2,
    AlwaysGrowth = 1 << 3,
    DeckOnlyGrowth = 1 << 4,
    ModifyHealHook = 1 << 5,
    ReturnFromExhaust = 1 << 6,
    SelfReturnFromExhaust = 1 << 7,

    /// <summary>
    /// Capabilities that can propagate through combat card generation / transformation pools.
    /// Note: <see cref="DeckOnlyGrowth"/> (<c>GeneticAlgorithm</c>, <c>TheScythe</c>, <c>ShowOff</c>)
    /// never propagates because combat-generated and transformed cards always have <c>HasDeckVersion == false</c>.
    /// </summary>
    PropagatableMask = HealOrMaxHp
        | PotionGen
        | UnknownGen
        | AlwaysGrowth
        | ModifyHealHook
        | ReturnFromExhaust,
}

/// <summary>
/// Immutable per-root precomputed lookup tables for zero-allocation subtree reachability analysis.
/// Built once off the hot path via monotone fixed-point closure over the exact frozen combat generation pools.
/// </summary>
internal sealed class HotSubtreeCapabilityTable
{
    public required HotEntityCapabilityFlags[] CardCaps { get; init; }
    public required HotEntityCapabilityFlags[] PowerCaps { get; init; }
    public required HotEntityCapabilityFlags[] PotionCaps { get; init; }
    public required HotEntityCapabilityFlags PersistentRelicCaps { get; init; }
    public required HotEntityCapabilityFlags Turn0BossRelicCaps { get; init; }
    public required HotEntityCapabilityFlags Turn1SetupRelicCaps { get; init; }
    public required bool HasAnyTurn0OrTurn1Relic { get; init; }
    public required bool HasHistoryCourseRelic { get; init; }
    public required byte GoopyEnchId { get; init; }
    public required ushort RegenPowerDefId { get; init; }
    public required ushort NightmarePowerDefId { get; init; }
    public required ushort KnifeTrapCardDefId { get; init; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasPermanentRelicBlocker(bool hasSozu, bool ignoreLongTermRewards)
    {
        HotEntityCapabilityFlags r = PersistentRelicCaps;
        if (r == HotEntityCapabilityFlags.None)
            return false;
        if ((r & (HotEntityCapabilityFlags.HealOrMaxHp | HotEntityCapabilityFlags.UnknownGen)) != 0)
            return true;
        if (!hasSozu && (r & HotEntityCapabilityFlags.PotionGen) != 0)
            return true;
        if (!ignoreLongTermRewards && (r & HotEntityCapabilityFlags.AlwaysGrowth) != 0)
            return true;
        return false;
    }

    /// <summary>
    /// Returns <c>true</c> iff a card-generation potion (<c>AttackPotion</c>, <c>SkillPotion</c>,
    /// <c>PowerPotion</c>, <c>ColorlessPotion</c>, <c>CosmicConcoction</c>, <c>OrobicAcid</c>,
    /// <c>BottledSong</c>) has a non-empty filtered generation pool whose full transitive closure
    /// cannot produce any healing, MaxHP gain, potion generation, growth upside, exhaust-pile return,
    /// <c>ModifyHealAmount</c> hook, or unknown generation.
    /// Never returns <c>true</c> for <c>EntropicBrew</c> or any unmapped/empty-pool potion.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPotionCardGenClean(ushort potionDefId, bool ignoreLongTermRewards, bool hasSozu)
    {
        if (potionDefId == 0 || potionDefId >= PotionCaps.Length)
            return false;
        HotEntityCapabilityFlags c = PotionCaps[potionDefId];
        if ((c & (HotEntityCapabilityFlags.HealOrMaxHp
                | HotEntityCapabilityFlags.UnknownGen
                | HotEntityCapabilityFlags.ModifyHealHook
                | HotEntityCapabilityFlags.ReturnFromExhaust)) != 0)
        {
            return false;
        }
        if (!hasSozu && (c & HotEntityCapabilityFlags.PotionGen) != 0)
            return false;
        if (!ignoreLongTermRewards && (c & HotEntityCapabilityFlags.AlwaysGrowth) != 0)
            return false;
        return true;
    }
}

/// <summary>
/// Precomputes the exact monotone fixed-point transitive closure over <see cref="HotRules"/>'s frozen
/// combat card generation pools (respecting STS2 <c>CardFactory.FilterForCombat</c> / <c>CanBeGeneratedInCombat</c>)
/// and provides a zero-allocation per-node subtree reachability scanner for dynamic L2/L3 re-enablement.
/// </summary>
internal static class HotSubtreeReachability
{
    private const int PoolColorless = 0;
    private const int PoolUnlockedChar = 1;
    private const int PoolUnlockedCharCommon = 2;
    private const int PoolCharAttack = 3;
    private const int PoolCharSkill = 4;
    private const int PoolCharPower = 5;
    private const int PoolOrobicAcid = 6;
    private const int PoolOtherChar = 7;
    private const int PoolOtherCharAttack = 8;
    private const int PoolFoolShoot = 9;
    private const int PoolMelody = 10;
    private const int PoolTarot = 11;
    private const int PoolTransformUnion = 12;
    private const int PoolCount = 13;

    public static HotSubtreeCapabilityTable BuildCapabilityTable(HotRules rules)
    {
        HotCardDef[] cards = rules.Cards;
        HotPowerDef[] powers = rules.Powers;
        HotRelicDef[] relics = rules.Relics;
        HotPotionDef[] potions = rules.Potions;

        HotEntityCapabilityFlags[] cardCaps = new HotEntityCapabilityFlags[cards.Length];

        // 1. Seed direct per-card capabilities (non-propagating + directly observable effects).
        for (int i = 1; i < cards.Length; i++)
        {
            HotCardDef? cd = cards[i];
            if (cd == null)
                continue;

            HotEntityCapabilityFlags flags = HotEntityCapabilityFlags.None;

            if (cd.CanHealPlayer || cd.CardId is HotCustomCardId.Feed or HotCustomCardId.NotYet)
                flags |= HotEntityCapabilityFlags.HealOrMaxHp;

            if (cd.CardId == HotCustomCardId.Alchemize)
                flags |= HotEntityCapabilityFlags.PotionGen | HotEntityCapabilityFlags.AlwaysGrowth;

            if (cd.CardId is HotCustomCardId.HandOfGreed
                or HotCustomCardId.TheHunt
                or HotCustomCardId.Feed
                or HotCustomCardId.Royalties
                or HotCustomCardId.ForbiddenGrimoire
                or HotCustomCardId.MadScience)
            {
                flags |= HotEntityCapabilityFlags.AlwaysGrowth;
            }
            else if (cd.CardId is HotCustomCardId.GeneticAlgorithm
                or HotCustomCardId.TheScythe
                or HotCustomCardId.ShowOff)
            {
                flags |= HotEntityCapabilityFlags.DeckOnlyGrowth;
            }

            if ((cd.HookMask & HotHookMask.ModifyHealAmount) != 0)
                flags |= HotEntityCapabilityFlags.ModifyHealHook;

            if (cd.CanReturnFromExhaust
                || cd.CardId == HotCustomCardId.Eidolon
                || string.Equals(cd.Entry, "EXHUME", StringComparison.Ordinal))
            {
                flags |= HotEntityCapabilityFlags.ReturnFromExhaust;
            }

            if (cd.CardId is HotCustomCardId.HowlFromBeyond
                or HotCustomCardId.MakeItSo
                or HotCustomCardId.Bombardment
                or HotCustomCardId.Bounce
                or HotCustomCardId.ThrummingHatchet
                or HotCustomCardId.Bolas)
            {
                flags |= HotEntityCapabilityFlags.SelfReturnFromExhaust;
            }

            // Inspect compiled bytecode ops for direct Heal or ApplyPowerSelf to heal/growth/gen powers.
            if (cd.OpCount > 0)
            {
                ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps((ushort)i);
                for (int k = 0; k < ops.Length; k++)
                {
                    HotCardOpKind opKind = ops[k].Op;
                    if (opKind == HotCardOpKind.Heal)
                    {
                        flags |= HotEntityCapabilityFlags.HealOrMaxHp;
                    }
                    else if (opKind == HotCardOpKind.ApplyPowerSelf)
                    {
                        ushort pDefId = (ushort)ops[k].Arg0;
                        if (pDefId > 0 && pDefId < powers.Length && powers[pDefId] is { } pd)
                        {
                            if (pd.CanHealPlayer || pd.PowerId == HotPowerId.RegenPower)
                                flags |= HotEntityCapabilityFlags.HealOrMaxHp;
                            if ((pd.HookMask & HotHookMask.ModifyHealAmount) != 0)
                                flags |= HotEntityCapabilityFlags.ModifyHealHook;
                            if (pd.PowerId is HotPowerId.RoyaltiesPower or HotPowerId.ForbiddenGrimoirePower or HotPowerId.ImprovementPower)
                                flags |= HotEntityCapabilityFlags.AlwaysGrowth;
                        }
                    }
                }
            }

            // Unmapped CanGenerateUnknown card (e.g. synthetic test card with CardId == None) stays conservatively unknown.
            if (cd.CanGenerateUnknown && cd.CardId != HotCustomCardId.Alchemize && ResolveCardGeneratorPool(cd.CardId) < 0)
                flags |= HotEntityCapabilityFlags.UnknownGen;

            cardCaps[i] = flags;
        }

        // 2. Monotone fixed-point transitive closure over all 13 combat generation / transformation pools.
        // Converges in <= 7 iterations because PropagatableMask has 6 bits.
        Span<HotEntityCapabilityFlags> poolCaps = stackalloc HotEntityCapabilityFlags[PoolCount];
        bool changed;
        int guard = 0;
        do
        {
            changed = false;
            guard++;
            ComputeAllPoolCaps(rules, cardCaps, poolCaps);

            for (int i = 1; i < cards.Length; i++)
            {
                HotCardDef? cd = cards[i];
                if (cd == null)
                    continue;

                HotEntityCapabilityFlags added = HotEntityCapabilityFlags.None;
                int poolIdx = ResolveCardGeneratorPool(cd.CardId);
                if (poolIdx >= 0)
                {
                    added |= poolCaps[poolIdx];
                }
                else if (cd.OpCount > 0)
                {
                    // Also handle bytecode cards applying one of the 7 generation powers.
                    ReadOnlySpan<HotCardEffectOp> ops = rules.GetCardOps((ushort)i);
                    for (int k = 0; k < ops.Length; k++)
                    {
                        if (ops[k].Op == HotCardOpKind.ApplyPowerSelf)
                        {
                            ushort pDefId = (ushort)ops[k].Arg0;
                            if (pDefId > 0 && pDefId < powers.Length && powers[pDefId] is { } pd)
                            {
                                int pPool = ResolvePowerGeneratorPool(pd.PowerId);
                                if (pPool >= 0)
                                    added |= poolCaps[pPool];
                            }
                        }
                    }
                }

                HotEntityCapabilityFlags next = cardCaps[i] | (added & HotEntityCapabilityFlags.PropagatableMask);
                if (next != cardCaps[i])
                {
                    cardCaps[i] = next;
                    changed = true;
                }
            }
        }
        while (changed && guard < 16);

        // Final refresh of poolCaps with converged cardCaps so powers/relics/potions observe exact closure.
        ComputeAllPoolCaps(rules, cardCaps, poolCaps);

        // 3. Precompute per-power capability flags.
        HotEntityCapabilityFlags[] powerCaps = new HotEntityCapabilityFlags[powers.Length];
        for (int i = 1; i < powers.Length; i++)
        {
            HotPowerDef? pd = powers[i];
            if (pd == null)
                continue;

            HotEntityCapabilityFlags flags = HotEntityCapabilityFlags.None;
            if (pd.CanHealPlayer || pd.PowerId == HotPowerId.RegenPower)
                flags |= HotEntityCapabilityFlags.HealOrMaxHp;
            if ((pd.HookMask & HotHookMask.ModifyHealAmount) != 0)
                flags |= HotEntityCapabilityFlags.ModifyHealHook;
            if (pd.PowerId == HotPowerId.ShowOffPower)
                flags |= HotEntityCapabilityFlags.AlwaysGrowth;

            int pPool = ResolvePowerGeneratorPool(pd.PowerId);
            if (pPool >= 0)
                flags |= poolCaps[pPool] & HotEntityCapabilityFlags.PropagatableMask;

            powerCaps[i] = flags;
        }

        // 4. Precompute per-potion capability flags (used for card-generation potions; EntropicBrew is always hazardous).
        HotEntityCapabilityFlags[] potionCaps = new HotEntityCapabilityFlags[potions.Length];
        for (int i = 1; i < potions.Length; i++)
        {
            HotPotionDef? pt = potions[i];
            if (pt == null)
                continue;

            HotCustomPotionId pid = pt.PotionId != HotCustomPotionId.None
                ? pt.PotionId
                : HotPotionCatalog.FindByEntry(pt.Entry);
            HotEntityCapabilityFlags flags = HotEntityCapabilityFlags.None;

            if (pid == HotCustomPotionId.EntropicBrew)
            {
                flags = HotEntityCapabilityFlags.HealOrMaxHp
                    | HotEntityCapabilityFlags.PotionGen
                    | HotEntityCapabilityFlags.UnknownGen;
            }
            else
            {
                if (pt.CanHealPlayer && pid != HotCustomPotionId.FairyInABottle && pid != HotCustomPotionId.HeartOfIron)
                    flags |= HotEntityCapabilityFlags.HealOrMaxHp;

                int potPool = ResolvePotionGeneratorPool(pid);
                if (potPool >= 0)
                    flags |= poolCaps[potPool] & HotEntityCapabilityFlags.PropagatableMask;
                else if (pt.CanGenerateUnknown)
                    flags |= HotEntityCapabilityFlags.UnknownGen;
            }

            potionCaps[i] = flags;
        }

        // 5. Partition active relics into Persistent / Turn-0 Boss / Turn-1 Setup capability masks.
        HotEntityCapabilityFlags persistentRelicCaps = HotEntityCapabilityFlags.None;
        HotEntityCapabilityFlags turn0BossRelicCaps = HotEntityCapabilityFlags.None;
        HotEntityCapabilityFlags turn1SetupRelicCaps = HotEntityCapabilityFlags.None;
        bool hasAnyTurn0OrTurn1Relic = false;

        HotActiveRelic[] activeRelics = rules.ActiveRelics;
        for (int i = 0; i < activeRelics.Length; i++)
        {
            ushort rDefId = activeRelics[i].RelicDefId;
            if (rDefId == 0 || rDefId >= relics.Length || relics[rDefId] is not { } rd)
                continue;

            if ((rd.HookMask & HotHookMask.ModifyHealAmount) != 0)
                persistentRelicCaps |= HotEntityCapabilityFlags.ModifyHealHook;

            switch (rd.RelicId)
            {
                // Post-combat heals modeled monotonically in PostCombatRelicHeal / MeatOnTheBone,
                // and LizardTail death-save always sets DeathSaveUseCount > 0.
                case HotRelicId.BurningBlood:
                case HotRelicId.BlackBlood:
                case HotRelicId.MeatOnTheBone:
                case HotRelicId.LizardTail:
                    break;

                // Pre-Turn-1 boss-only heals (BeforeSideTurnStart on PlayerTurnNumber == 0).
                case HotRelicId.Pantograph:
                case HotRelicId.BathRobes:
                    if (rules.IsBossEncounter)
                    {
                        turn0BossRelicCaps |= HotEntityCapabilityFlags.HealOrMaxHp;
                        hasAnyTurn0OrTurn1Relic = true;
                    }
                    break;

                // Turn-1-only setup heals (AfterSideTurnStart on Turn <= 1).
                case HotRelicId.BathTowel:
                case HotRelicId.BloodVial:
                case HotRelicId.FakeBloodVial:
                    turn1SetupRelicCaps |= HotEntityCapabilityFlags.HealOrMaxHp;
                    hasAnyTurn0OrTurn1Relic = true;
                    break;

                // Turn-1-only setup card generation relics (pool-closure refined AND expire after Turn-1 setup).
                case HotRelicId.BigHat:
                case HotRelicId.ChoicesParadox:
                case HotRelicId.VexingPuzzlebox:
                {
                    HotEntityCapabilityFlags gc = poolCaps[PoolUnlockedChar] & HotEntityCapabilityFlags.PropagatableMask;
                    if (gc != HotEntityCapabilityFlags.None)
                    {
                        turn1SetupRelicCaps |= gc;
                        hasAnyTurn0OrTurn1Relic = true;
                    }
                    break;
                }

                case HotRelicId.OrangeDough:
                case HotRelicId.Toolbox:
                {
                    HotEntityCapabilityFlags gc = poolCaps[PoolColorless] & HotEntityCapabilityFlags.PropagatableMask;
                    if (gc != HotEntityCapabilityFlags.None)
                    {
                        turn1SetupRelicCaps |= gc;
                        hasAnyTurn0OrTurn1Relic = true;
                    }
                    break;
                }

                case HotRelicId.Ocarina:
                {
                    HotEntityCapabilityFlags gc = poolCaps[PoolMelody] & HotEntityCapabilityFlags.PropagatableMask;
                    if (gc != HotEntityCapabilityFlags.None)
                    {
                        turn1SetupRelicCaps |= gc;
                        hasAnyTurn0OrTurn1Relic = true;
                    }
                    break;
                }

                // Every-turn card generation relic (pool-closure refined).
                case HotRelicId.Crossbow:
                    persistentRelicCaps |= poolCaps[PoolCharAttack] & HotEntityCapabilityFlags.PropagatableMask;
                    break;

                default:
                    if (rd.CanHealPlayer)
                        persistentRelicCaps |= HotEntityCapabilityFlags.HealOrMaxHp;
                    if (rd.CanGenerateUnknown)
                        persistentRelicCaps |= HotEntityCapabilityFlags.UnknownGen;
                    break;
            }
        }

        return new HotSubtreeCapabilityTable
        {
            CardCaps = cardCaps,
            PowerCaps = powerCaps,
            PotionCaps = potionCaps,
            PersistentRelicCaps = persistentRelicCaps,
            Turn0BossRelicCaps = turn0BossRelicCaps,
            Turn1SetupRelicCaps = turn1SetupRelicCaps,
            HasAnyTurn0OrTurn1Relic = hasAnyTurn0OrTurn1Relic,
            HasHistoryCourseRelic = rules.HasRelic(HotRelicId.HistoryCourse),
            GoopyEnchId = rules.GetEnchantmentDefId(HotEnchantmentId.Goopy),
            RegenPowerDefId = rules.GetPowerDefId(HotPowerId.RegenPower),
            NightmarePowerDefId = rules.GetPowerDefId(HotPowerId.NightmarePower),
            KnifeTrapCardDefId = rules.GetCardDefId(HotCustomCardId.KnifeTrap),
        };
    }

    /// <summary>
    /// Zero-allocation per-node subtree reachability scan over live Hand/Draw/Discard/Play piles,
    /// <c>HistoryCourseCard</c>, <c>DetachedCards</c>, active Player powers (including <c>RegenPower</c>,
    /// <c>NightmarePower</c> targets, <c>ShowOffPower</c>, and generation powers), remaining Turn-0/Turn-1
    /// and persistent relics, live combat-generated potions, and conditionally the Exhaust pile whenever
    /// any exhaust-returner (<c>Eidolon</c>/<c>Exhume</c>) or self-returning Exhaust card is reachable.
    /// Pure deterministic function of state + rules + policy flags (0 B managed allocation).
    /// </summary>
    public static HotSubtreeHazardFlags ScanStateHazards(
        in CombatHotState s,
        HotColdSidecar? cold,
        HotRules rules,
        bool hasSozu,
        bool ignoreLongTermRewards)
    {
        HotSubtreeCapabilityTable table = rules.SubtreeCapabilities;
        HotEntityCapabilityFlags[] cardCaps = table.CardCaps;
        HotEntityCapabilityFlags[] powerCaps = table.PowerCaps;

        HotSubtreeHazardFlags hazards = HotSubtreeHazardFlags.Scanned;
        if ((s.ActiveHookMask & (ulong)HotHookMask.ModifyHealAmount) != 0)
            hazards |= HotSubtreeHazardFlags.ModifyHealHook;
        if (s.CombatGeneratedPotionMask != 0)
            hazards |= HotSubtreeHazardFlags.LiveCombatGeneratedPotion;

        // 1. Active relics (pre-partitioned into Persistent / Turn-0 Boss / Turn-1 Setup -> O(1)).
        HotEntityCapabilityFlags acc = table.PersistentRelicCaps;
        if (table.HasAnyTurn0OrTurn1Relic)
        {
            if (s.PlayerTurnNumber == 0)
                acc |= table.Turn0BossRelicCaps;
            bool turn1SetupPending = s.PlayerTurnNumber == 0
                || (s.PlayerTurnNumber == 1 && (s.CombatFlags & HotCombatFlags.PendingTurnSetup) != 0);
            if (turn1SetupPending)
                acc |= table.Turn1SetupRelicCaps;
        }

        // 2. Active Player powers (RegenPower, ShowOffPower, NightmarePower targets, generation/heal powers).
        ushort regenDefId = table.RegenPowerDefId;
        ushort nightmareDefId = table.NightmarePowerDefId;
        int powerCount = s.PowerCount;
        for (int i = 0; i < powerCount; i++)
        {
            ref readonly HotPower p = ref s.Powers[i];
            if (p.OwnerSlot != 0 || p.Amount == 0)
                continue;

            ushort pDefId = p.PowerDefId;
            if (pDefId == regenDefId && regenDefId != 0)
                hazards |= HotSubtreeHazardFlags.ActiveRegenPower | HotSubtreeHazardFlags.NonPotionHealOrMaxHp;

            if (pDefId > 0 && pDefId < powerCaps.Length)
                acc |= powerCaps[pDefId];

            if (pDefId == nightmareDefId && nightmareDefId != 0)
            {
                // TriggerNightmarePower clones either DetachedCards[Aux0] (covered below), or
                // FindCardIndexByUidAnyPile(AuxCardUid) (which can live in Exhaust!), or Cards[Aux0].
                if (p.AuxCardUid != 0)
                {
                    int total = s.TotalCardCount;
                    bool found = false;
                    for (int c = 0; c < total; c++)
                    {
                        if (s.Cards[c].CardUid == p.AuxCardUid)
                        {
                            ushort nmDefId = s.Cards[c].CardDefId;
                            if (nmDefId > 0 && nmDefId < cardCaps.Length)
                                acc |= cardCaps[nmDefId] & HotEntityCapabilityFlags.PropagatableMask;
                            found = true;
                            break;
                        }
                    }
                    if (!found && p.Aux0 > 0 && p.Aux0 < cardCaps.Length)
                        acc |= cardCaps[p.Aux0] & HotEntityCapabilityFlags.PropagatableMask;
                }
            }
        }

        // 3. Live card zones: Hand | Draw | Discard (0 .. ExhaustStart - 1) and Play (PlayStart .. TotalCardCount - 1).
        byte goopyEnchId = table.GoopyEnchId;
        ushort knifeTrapDefId = table.KnifeTrapCardDefId;
        bool hasKnifeTrap = false;

        int liveEnd = s.ExhaustStart;
        for (int i = 0; i < liveEnd; i++)
        {
            ref readonly HotCard card = ref s.Cards[i];
            AccumulateLiveCard(in card, cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
            if (knifeTrapDefId != 0 && card.CardDefId == knifeTrapDefId)
                hasKnifeTrap = true;
        }

        int playStart = s.PlayStart;
        int playEnd = playStart + s.PlayCount;
        for (int i = playStart; i < playEnd; i++)
        {
            ref readonly HotCard card = ref s.Cards[i];
            AccumulateLiveCard(in card, cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
            if (knifeTrapDefId != 0 && card.CardDefId == knifeTrapDefId)
                hasKnifeTrap = true;
        }

        // 4. HistoryCourseCard (replayed as a dupe at start of next turn).
        if ((s.CombatFlags & HotCombatFlags.HasHistoryCourseCard) != 0 && s.HistoryCourseCard.CardDefId != 0)
        {
            AccumulateLiveCard(in s.HistoryCourseCard, cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
            if (knifeTrapDefId != 0 && s.HistoryCourseCard.CardDefId == knifeTrapDefId)
                hasKnifeTrap = true;
        }

        // 5. DetachedCards (Nightmare / Stasis / root-captured detached cards).
        if (cold?.DetachedCards is { Length: > 0 } detached)
        {
            for (int i = 0; i < detached.Length; i++)
            {
                ref readonly HotCard card = ref detached[i];
                AccumulateLiveCard(in card, cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
                if (knifeTrapDefId != 0 && card.CardDefId == knifeTrapDefId)
                    hasKnifeTrap = true;
            }
        }

        // 6. Exhaust pile:
        //    - If any reachable card/power/relic/generated-pool can return cards from Exhaust (Eidolon / Exhume),
        //      conservatively include ALL cards currently in Exhaust!
        //    - Otherwise, only inspect self-returning Exhaust cards (HowlFromBeyond / MakeItSo / Bombardment /
        //      Bounce / ThrummingHatchet / Bolas) and Exhaust Shivs when KnifeTrap is live.
        if (s.ExhaustCount > 0)
        {
            int exhStart = s.ExhaustStart;
            int exhEnd = exhStart + s.ExhaustCount;
            if ((acc & HotEntityCapabilityFlags.ReturnFromExhaust) != 0)
            {
                for (int i = exhStart; i < exhEnd; i++)
                    AccumulateLiveCard(in s.Cards[i], cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
            }
            else
            {
                HotCardDef[] cardDefs = rules.Cards;
                for (int i = exhStart; i < exhEnd; i++)
                {
                    ref readonly HotCard card = ref s.Cards[i];
                    ushort defId = card.CardDefId;
                    if (defId == 0 || defId >= cardCaps.Length)
                        continue;
                    HotEntityCapabilityFlags cc = cardCaps[defId];
                    bool canSelfTrigger = (cc & HotEntityCapabilityFlags.SelfReturnFromExhaust) != 0
                        || (hasKnifeTrap && defId < cardDefs.Length && cardDefs[defId].IsShivTag);
                    if (canSelfTrigger)
                        AccumulateLiveCard(in card, cardCaps, goopyEnchId, ignoreLongTermRewards, ref acc);
                }
            }
        }

        // 7. Project accumulated entity capabilities into HotSubtreeHazardFlags.
        if ((acc & HotEntityCapabilityFlags.HealOrMaxHp) != 0)
            hazards |= HotSubtreeHazardFlags.NonPotionHealOrMaxHp;
        if (!hasSozu && (acc & HotEntityCapabilityFlags.PotionGen) != 0)
            hazards |= HotSubtreeHazardFlags.PotionGeneration;
        if ((acc & HotEntityCapabilityFlags.UnknownGen) != 0)
            hazards |= HotSubtreeHazardFlags.UnknownGeneration;
        if (!ignoreLongTermRewards && (acc & HotEntityCapabilityFlags.AlwaysGrowth) != 0)
            hazards |= HotSubtreeHazardFlags.GrowthUpside;
        if ((acc & HotEntityCapabilityFlags.ModifyHealHook) != 0)
            hazards |= HotSubtreeHazardFlags.ModifyHealHook;

        return hazards;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateLiveCard(
        in HotCard card,
        HotEntityCapabilityFlags[] cardCaps,
        byte goopyEnchId,
        bool ignoreLongTermRewards,
        ref HotEntityCapabilityFlags acc)
    {
        ushort defId = card.CardDefId;
        if (defId > 0 && defId < cardCaps.Length)
        {
            HotEntityCapabilityFlags cc = cardCaps[defId];
            if (cc != HotEntityCapabilityFlags.None)
            {
                acc |= cc & HotEntityCapabilityFlags.PropagatableMask;
                if (!ignoreLongTermRewards
                    && (cc & HotEntityCapabilityFlags.DeckOnlyGrowth) != 0
                    && (card.Flags & HotCardFlags.HasDeckVersion) != 0)
                {
                    acc |= HotEntityCapabilityFlags.AlwaysGrowth;
                }
            }
        }

        if (!ignoreLongTermRewards
            && goopyEnchId != 0
            && card.EnchId == goopyEnchId
            && (card.Flags & HotCardFlags.HasDeckVersion) != 0)
        {
            acc |= HotEntityCapabilityFlags.AlwaysGrowth;
        }
    }

    private static int ResolveCardGeneratorPool(HotCustomCardId cardId) => cardId switch
    {
        HotCustomCardId.Quasar
            or HotCustomCardId.BundleOfJoy
            or HotCustomCardId.Largesse
            or HotCustomCardId.ManifestAuthority
            or HotCustomCardId.JackOfAllTrades
            or HotCustomCardId.SpectrumShift
            or HotCustomCardId.TheHierophant => PoolColorless,

        HotCustomCardId.Discovery
            or HotCustomCardId.Jackpot
            or HotCustomCardId.Stoke
            or HotCustomCardId.CallOfTheVoid
            or HotCustomCardId.MadScience => PoolUnlockedChar,

        HotCustomCardId.HelloWorld => PoolUnlockedCharCommon,

        HotCustomCardId.InfernalBlade
            or HotCustomCardId.Metamorphosis
            or HotCustomCardId.Calamity => PoolCharAttack,

        HotCustomCardId.Distraction => PoolCharSkill,

        HotCustomCardId.WhiteNoise
            or HotCustomCardId.Abundance
            or HotCustomCardId.CreativeAi => PoolCharPower,

        HotCustomCardId.Splash => PoolOtherCharAttack,
        HotCustomCardId.TheLovers => PoolOtherChar,
        HotCustomCardId.BlotOutTheSky => PoolFoolShoot,
        HotCustomCardId.MythicForm => PoolTarot,
        HotCustomCardId.Entropy => PoolTransformUnion,
        _ => -1,
    };

    private static int ResolvePowerGeneratorPool(HotPowerId powerId) => powerId switch
    {
        HotPowerId.CalamityPower => PoolCharAttack,
        HotPowerId.CreativeAiPower => PoolCharPower,
        HotPowerId.HelloWorldPower => PoolUnlockedCharCommon,
        HotPowerId.CallOfTheVoidPower => PoolUnlockedChar,
        HotPowerId.SpectrumShiftPower => PoolColorless,
        HotPowerId.MythicFormPower => PoolTarot,
        HotPowerId.EntropyPower => PoolTransformUnion,
        _ => -1,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsGeneratorPotionId(HotCustomPotionId potionId)
        => potionId == HotCustomPotionId.EntropicBrew || ResolvePotionGeneratorPool(potionId) >= 0;

    private static int ResolvePotionGeneratorPool(HotCustomPotionId potionId) => potionId switch
    {
        HotCustomPotionId.AttackPotion => PoolCharAttack,
        HotCustomPotionId.SkillPotion => PoolCharSkill,
        HotCustomPotionId.PowerPotion => PoolCharPower,
        HotCustomPotionId.ColorlessPotion or HotCustomPotionId.CosmicConcoction => PoolColorless,
        HotCustomPotionId.OrobicAcid => PoolOrobicAcid,
        HotCustomPotionId.BottledSong => PoolMelody,
        _ => -1,
    };

    private static void ComputeAllPoolCaps(
        HotRules rules,
        HotEntityCapabilityFlags[] cardCaps,
        Span<HotEntityCapabilityFlags> poolCaps)
    {
        ushort[] colorlessSrc = rules.CombatColorlessPool.Length > 0
            ? rules.CombatColorlessPool
            : rules.UnlockedColorlessCardPool;
        poolCaps[PoolColorless] = ComputeSimplePoolCaps(colorlessSrc, cardCaps);
        poolCaps[PoolUnlockedChar] = ComputeSimplePoolCaps(rules.UnlockedCharacterCardPool, cardCaps);

        // HelloWorldPower filters UnlockedCharacterCardPool to CardRarity.Common; empty source pool -> UnknownGen.
        if (rules.UnlockedCharacterCardPool.Length == 0)
        {
            poolCaps[PoolUnlockedCharCommon] = HotEntityCapabilityFlags.UnknownGen;
        }
        else
        {
            HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
            ushort[] src = rules.UnlockedCharacterCardPool;
            HotCardDef[] defs = rules.Cards;
            for (int i = 0; i < src.Length; i++)
            {
                ushort id = src[i];
                if (id > 0 && id < defs.Length && defs[id] is { Rarity: CardRarity.Common })
                    c |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
            }
            poolCaps[PoolUnlockedCharCommon] = c;
        }

        poolCaps[PoolCharAttack] = ComputeSimplePoolCaps(rules.CombatCharacterAttackPool, cardCaps);
        poolCaps[PoolCharSkill] = ComputeSimplePoolCaps(rules.CombatCharacterSkillPool, cardCaps);
        poolCaps[PoolCharPower] = ComputeSimplePoolCaps(rules.CombatCharacterPowerPool, cardCaps);
        poolCaps[PoolOrobicAcid] = poolCaps[PoolCharAttack] | poolCaps[PoolCharSkill] | poolCaps[PoolCharPower];

        ushort[] otherSrc = rules.OtherCharacterCardPool.Length > 0
            ? rules.OtherCharacterCardPool
            : rules.UnlockedCharacterCardPool;
        poolCaps[PoolOtherChar] = ComputeSimplePoolCaps(otherSrc, cardCaps);

        // Splash filters OtherCharacterCardPool to CardType.Attack; empty OtherCharacterCardPool -> UnknownGen.
        if (rules.OtherCharacterCardPool.Length == 0)
        {
            poolCaps[PoolOtherCharAttack] = HotEntityCapabilityFlags.UnknownGen;
        }
        else
        {
            HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
            ushort[] src = rules.OtherCharacterCardPool;
            HotCardDef[] defs = rules.Cards;
            for (int i = 0; i < src.Length; i++)
            {
                ushort id = src[i];
                if (id > 0 && id < defs.Length && defs[id] is { Type: CardType.Attack })
                    c |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
            }
            poolCaps[PoolOtherCharAttack] = c;
        }

        // BlotOutTheSky pulls Shoot-tagged combat-generatable cards from Fool domain pool (fallback UnlockedCharacterCardPool).
        int foolIdx = (int)HotCardDomain.Fool;
        ushort[] foolSrc = (uint)foolIdx < (uint)rules.UnlockedCharacterPoolsByDomain.Length
            && rules.UnlockedCharacterPoolsByDomain[foolIdx] is { Length: > 0 } foolPool
            ? foolPool
            : rules.UnlockedCharacterCardPool;
        if (foolSrc.Length == 0)
        {
            poolCaps[PoolFoolShoot] = HotEntityCapabilityFlags.UnknownGen;
        }
        else
        {
            HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
            HotCardDef[] defs = rules.Cards;
            for (int i = 0; i < foolSrc.Length; i++)
            {
                ushort id = foolSrc[i];
                if (id > 0 && id < defs.Length && defs[id] is { IsShootTag: true, CanBeGeneratedInCombat: true })
                    c |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
            }
            poolCaps[PoolFoolShoot] = c;
        }

        // Ocarina / BottledSong scan Melody-tagged cards across UnlockedCharacterCardPool + OtherCharacterCardPool.
        if (rules.UnlockedCharacterCardPool.Length == 0 && rules.OtherCharacterCardPool.Length == 0)
        {
            poolCaps[PoolMelody] = HotEntityCapabilityFlags.UnknownGen;
        }
        else
        {
            HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
            AccumulateMelodyPoolCaps(rules.UnlockedCharacterCardPool, rules.Cards, cardCaps, ref c);
            AccumulateMelodyPoolCaps(rules.OtherCharacterCardPool, rules.Cards, cardCaps, ref c);
            poolCaps[PoolMelody] = c;
        }

        poolCaps[PoolTarot] = ComputeSimplePoolCaps(rules.TarotCardPool, cardCaps);

        // EntropyPower transforms hand cards via TransformCardToRandomInCombat across all unlocked transform pools.
        if (rules.UnlockedCharacterCardPool.Length == 0 && colorlessSrc.Length == 0)
        {
            poolCaps[PoolTransformUnion] = HotEntityCapabilityFlags.UnknownGen;
        }
        else
        {
            HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
            AccumulateTransformPoolCaps(rules.UnlockedCharacterCardPool, rules.Cards, cardCaps, requireStandardRarity: true, ref c);
            AccumulateTransformPoolCaps(colorlessSrc, rules.Cards, cardCaps, requireStandardRarity: true, ref c);
            AccumulateTransformPoolCaps(rules.TarotCardPool, rules.Cards, cardCaps, requireStandardRarity: true, ref c);
            AccumulateTransformPoolCaps(rules.UnlockedCurseCardPool, rules.Cards, cardCaps, requireStandardRarity: false, ref c);
            AccumulateTransformPoolCaps(rules.UnlockedStatusCardPool, rules.Cards, cardCaps, requireStandardRarity: false, ref c);
            AccumulateTransformPoolCaps(rules.UnlockedTokenCardPool, rules.Cards, cardCaps, requireStandardRarity: false, ref c);
            ushort[][] byDomain = rules.UnlockedCharacterPoolsByDomain;
            for (int d = 0; d < byDomain.Length; d++)
            {
                if (byDomain[d] is { Length: > 0 } domPool)
                    AccumulateTransformPoolCaps(domPool, rules.Cards, cardCaps, requireStandardRarity: true, ref c);
            }
            poolCaps[PoolTransformUnion] = c;
        }
    }

    private static HotEntityCapabilityFlags ComputeSimplePoolCaps(
        ushort[] pool,
        HotEntityCapabilityFlags[] cardCaps)
    {
        if (pool == null || pool.Length == 0)
            return HotEntityCapabilityFlags.UnknownGen;

        HotEntityCapabilityFlags c = HotEntityCapabilityFlags.None;
        for (int i = 0; i < pool.Length; i++)
        {
            ushort id = pool[i];
            if (id > 0 && id < cardCaps.Length)
                c |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
        }
        return c;
    }

    private static void AccumulateMelodyPoolCaps(
        ushort[] pool,
        HotCardDef[] defs,
        HotEntityCapabilityFlags[] cardCaps,
        ref HotEntityCapabilityFlags acc)
    {
        if (pool == null)
            return;
        for (int i = 0; i < pool.Length; i++)
        {
            ushort id = pool[i];
            if (id > 0 && id < defs.Length && defs[id] is { MelodyTagMask: not 0 })
                acc |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
        }
    }

    private static void AccumulateTransformPoolCaps(
        ushort[] pool,
        HotCardDef[] defs,
        HotEntityCapabilityFlags[] cardCaps,
        bool requireStandardRarity,
        ref HotEntityCapabilityFlags acc)
    {
        if (pool == null)
            return;
        for (int i = 0; i < pool.Length; i++)
        {
            ushort id = pool[i];
            if (id == 0 || id >= defs.Length || defs[id] is not { CanBeGeneratedInCombat: true } def)
                continue;
            if (requireStandardRarity && def.Rarity is not (CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare))
                continue;
            acc |= cardCaps[id] & HotEntityCapabilityFlags.PropagatableMask;
        }
    }
}

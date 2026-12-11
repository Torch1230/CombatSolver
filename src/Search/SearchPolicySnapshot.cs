namespace CombatSolver;

internal sealed record SearchPolicySnapshot(
    SolverSearchProfile Profile,
    SolverPotionPolicy PotionPolicy,
    PotionStrategySnapshot PotionStrategy,
    bool DetailedDiagnostics,
    bool VerifyIncrementalSearch,
    bool FixedBudget,
    bool MeasurePhasePerformance,
    int MaxDegreeOfParallelism,
    int? BudgetOverrideMilliseconds,
    bool IncludeTurnSetup,
    SolverTheftPolicy? TheftPolicy,
    BossHpStrategy ActTransitionBossHpStrategy,
    BossHpStrategy FinalBossHpStrategy,
    int AcceptableBattleHpLoss,
    SearchDiagnosticsSink Diagnostics)
{
    public bool PredictPotionReward { get; init; }
    public bool Act3BossStrategy { get; init; }

    internal static bool IsAct3BossEncounter(int actIndex, string? encounterId)
        => actIndex == 2 && encounterId is "TEST_SUBJECT_BOSS" or "AEONGLASS_BOSS" or "QUEEN_BOSS";

    public GrowthValues GrowthBudgets { get; init; }
    public IReadOnlyList<RelicCounterTarget> RelicTargets { get; init; } = Array.Empty<RelicCounterTarget>();

    public bool RelicTargetsSatisfied(RelicCounterEvaluation value)
        => RelicTargets.All(target => (value.SatisfiedMask & (1UL << (int)target.Id)) != 0);

    public int? BrightestFlameMaxHpLossLimit { get; init; }
    public RetainCardRandomnessRule[] RetainCardRandomnessRules { get; init; } = [];
    public bool HasNeverPlayRetainCardRules
        => RetainCardRandomnessPolicy.HasNeverPlayRules(RetainCardRandomnessRules);
    public GrowthOpportunityTargets GrowthOpportunityTargets { get; init; } = GrowthOpportunityTargets.Empty;
    public bool HasGrowthTargets => GrowthOpportunityTargets.HasTargets;

    /// <summary>转置支配表的合并条目上限；0 表示不设上限。</summary>
    public int TranspositionEntryLimit { get; init; } = DefaultTranspositionEntryLimit;

    internal const int DefaultTranspositionEntryLimit = 1_000_000;
    internal const double DefaultMaxCombatSolveSeconds = 300.0d;
    internal const double MinMaxCombatSolveSeconds = 1.0d;
    internal const double MaxMaxCombatSolveSeconds = 600.0d;

    /// <summary>
    /// Enables 3-stage outcome-driven Anytime Adaptive Escalation (Stage 1 W=96 -> Stage 2 W=240 -> Stage 3 W=320).
    /// </summary>
    public bool AdaptiveEscalationEnabled { get; init; } = true;

    public bool EnableAnytimePortfolio { get; init; } = true;
    internal long? PortfolioMaxTotalExpandedNodes { get; init; }

    /// <summary>
    /// Live gameplay real-time wall-clock ceiling in seconds for multi-stage deepening (Stage 2/3),
    /// default 300.0s (range 1..600s). Ignored for escalation gating when <see cref="FixedBudget"/> is true.
    /// </summary>
    public double MaxCombatSolveSeconds { get; init; } = DefaultMaxCombatSolveSeconds;

    /// <summary>
    /// Optional wall-clock ceiling in seconds to auto-extend an unwon search beyond
    /// <see cref="MaxCombatSolveSeconds"/>; <c>0</c> disables auto-extension.
    /// </summary>
    public double UnwonExtendMaxSeconds { get; init; } = 0d;

    /// <summary>
    /// Optional post-pass hallway early-stop ceiling on <c>ProjectedBattleHpLost</c>; <c>null</c> disables.
    /// </summary>
    public int? PostPassEarlyStopMaxHpLoss { get; init; }

    /// <summary>
    /// Minimum elapsed seconds before <see cref="PostPassEarlyStopMaxHpLoss"/> may stop search.
    /// </summary>
    public double PostPassEarlyStopMinSeconds { get; init; } = 0d;

    /// <summary>
    /// Stagnation early-stop window in seconds after the last safe-win improvement (zero paid potions); <c>0</c> disables.
    /// </summary>
    public double WinStagnationStopSeconds { get; init; } = 0d;

    /// <summary>
    /// Stagnation early-stop window in seconds after the last safe-win improvement when paid potions are used; <c>0</c> disables.
    /// </summary>
    public double PaidPotionStagnationStopSeconds { get; init; } = 0d;

    /// <summary>
    /// Minimum elapsed seconds before stagnation early-stop may trigger.
    /// </summary>
    public double WinStagnationMinSeconds { get; init; } = 0d;

    /// <summary>
    /// Explicit master enable gate for deterministic node/pass stopping (<c>det_node_v1</c>).
    /// Default <c>false</c>; when disabled, all <c>Deterministic*</c> / <c>EnableDetNodeStagnation</c>
    /// fields are ignored and legacy wall-clock / Plan B behavior is preserved identically.
    /// </summary>
    public bool DeterministicNodeBudgetEnabled { get; init; } = false;

    /// <summary>
    /// Explicit boolean enable gate for deterministic safe-win stagnation early-stop (Part A).
    /// Requires <see cref="DeterministicNodeBudgetEnabled"/> and at least one positive threshold
    /// (<c>reqPasses &gt; 0 || reqNodes &gt; 0</c>) so zero thresholds can never trigger stopping.
    /// </summary>
    public bool EnableDetNodeStagnation { get; init; } = false;

    /// <summary>Full-pass (<c>RunMember</c>) stagnation threshold after last zero-paid safe-win improvement; <c>0</c> disables the pass term.</summary>
    public int DeterministicWinStagnationPasses { get; init; } = 0;

    /// <summary>Full-pass stagnation threshold when incumbent safe-win uses optional paid potions; <c>0</c> inherits zero-paid threshold.</summary>
    public int DeterministicPaidPotionStagnationPasses { get; init; } = 0;

    /// <summary>Committed-parent stagnation threshold after last zero-paid safe-win improvement; <c>0</c> disables the node term.</summary>
    public long DeterministicWinStagnationNodes { get; init; } = 0L;

    /// <summary>Committed-parent stagnation threshold when incumbent safe-win uses optional paid potions; <c>0</c> inherits zero-paid threshold.</summary>
    public long DeterministicPaidPotionStagnationNodes { get; init; } = 0L;

    /// <summary>Minimum cumulative committed parents before deterministic Part A/B early-stop may trigger.</summary>
    public long DeterministicMinNodesBeforeEarlyStop { get; init; } = 0L;

    /// <summary>Optional non-boss, non-elite post-pass early-stop ceiling on <c>ProjectedBattleHpLost</c> (Part B, zero wall-clock checks); <c>null</c> disables.</summary>
    public int? DeterministicHallwayEarlyStopMaxHpLoss { get; init; } = null;

    /// <summary>Base cumulative committed-parent budget for <c>det_node_v1</c> (Part C); <c>0</c> disables the base cap.</summary>
    public long DeterministicBaseTotalNodes { get; init; } = 0L;

    /// <summary>Auto-extended cumulative committed-parent ceiling when unwon at <see cref="DeterministicBaseTotalNodes"/>; active iff greater than base.</summary>
    public long DeterministicUnwonExtendTotalNodes { get; init; } = 0L;

    /// <summary>Explicit Stage 4 portfolio width ceiling under <c>det_node_v1</c>, decoupling the legacy 5,000 ms cliff; <c>0</c> defaults to 1,920.</summary>
    public int DeterministicWidthCeilingOverride { get; init; } = 0;

    /// <summary>Optional per-pass member node ceiling override when unwon under <c>det_node_v1</c>; <c>0</c> keeps the conservative 2,000,000 default.</summary>
    public int DeterministicUnwonMemberNodeCeiling { get; init; } = 0;

    /// <summary>When <c>true</c> under <c>det_node_v1</c>, allows unwon <c>TurnLimit</c>/<c>BossStagnation</c>/<c>ProgressStall</c> passes to widen without stranding on <c>HitTurnNodeLimit</c>.</summary>
    public bool DeterministicWidenUnwonOnHorizonStop { get; init; } = false;

    /// <summary>Separate hard wall-clock safety watchdog (ms) for pathological runaway hangs under <c>det_node_v1</c>; <c>null</c> or <c>&lt;= 0</c> disables.</summary>
    public int? DeterministicSafetyWatchdogMilliseconds { get; init; } = null;

    /// <summary>Purely diagnostic flag capturing canonical DOP-invariant wave/pass boundary trace events on <see cref="SolverResult"/>.</summary>
    public bool CaptureDeterministicBoundaryTrace { get; init; } = false;

    /// <summary>
    /// Enables Stage 8C turn-boundary 2-pilot deterministic fast rollouts and exact victory promotion.
    /// Default <c>true</c>; can be toggled off via <c>--no-rollout</c> in offline A/B harnesses.
    /// </summary>
    public bool EnableTurnBoundaryRollouts { get; init; } = true;

    public bool StopAtAcceptableBattleHpLoss { get; init; } = true;

    public bool CanStopAtHpTarget => StopAtAcceptableBattleHpLoss
        && (!EffectiveHasGrowthTargets || GrowthOpportunityTargets.IsBounded);

    public bool GrowthTargetSatisfied(GrowthValues rewards)
        => CanStopAtHpTarget
            && (!EffectiveHasGrowthTargets || GrowthOpportunityTargets.IsSatisfiedBy(rewards));

    public int MinimumRequiredPotionUses(int alreadyUsed)
        => Math.Max(PotionStrategy.Directives.Count(d => d.Directive == SolverPotionDirective.Force),
            PotionPolicy == SolverPotionPolicy.RequireAtLeastOne && alreadyUsed == 0 ? 1 : 0);

    public bool IgnoreLongTermRewards { get; init; }
    public GrowthValues EffectiveGrowthBudgets => IgnoreLongTermRewards ? default : GrowthBudgets;
    public bool EffectiveHasGrowthTargets => !IgnoreLongTermRewards && HasGrowthTargets;
    public int TranspositionPruningDisabledMask { get; init; }
    public SearchInteractionState? Interaction { get; init; }
}

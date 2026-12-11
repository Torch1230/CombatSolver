using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CombatSolver.HotSearch;
using Godot;

namespace CombatSolver;

internal enum SolverDeploymentFastMode
{
    FollowGame,
    Normal,
    Fast,
    Instant,
}

internal enum SolverSearchCompletionNotificationMode
{
    OnlyWhenGameInBackground,
    Always,
}

internal enum SolverOverlayTheme
{
    Dark,
    Light,
}

internal enum SolverPerformancePreset
{
    Low,
    Medium,
    High,
    VeryHigh,
    Custom,
}

internal enum SolverPotionPolicy
{
    Disabled,
    Smart,
    RequireAtLeastOne,
}

internal enum BossHpStrategy
{
    ProgressionFirst,
    MinimizeHpLoss,
}

internal readonly record struct PersistedPotionDirective(
    int Slot,
    string PotionId,
    SolverPotionDirective Directive);

internal sealed record SolverPerformanceValues(
    SolverSearchProfile Profile);

internal sealed record SolverSettingsData
{
    // Read pre-unified settings once; new files contain only Search* budget values.
    [JsonPropertyName("deepTimeLimitSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LegacyDeepTimeLimitSeconds { get => null; init { if (!SearchTimeLimitSeconds.HasValue) SearchTimeLimitSeconds = value; } }
    [JsonPropertyName("deepBeamWidth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepBeamWidth { get => null; init { if (!SearchBeamWidth.HasValue) SearchBeamWidth = value; } }
    [JsonPropertyName("deepPotionFreeBeamWidth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepPotionFreeBeamWidth { get => null; init { if (!SearchPotionFreeBeamWidth.HasValue) SearchPotionFreeBeamWidth = value; } }
    [JsonPropertyName("deepPotionBeamWidth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepPotionBeamWidth { get => null; init { if (!SearchPotionBeamWidth.HasValue) SearchPotionBeamWidth = value; } }
    [JsonPropertyName("deepMaxExpandedNodes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepMaxExpandedNodes { get => null; init { if (!SearchMaxExpandedNodes.HasValue) SearchMaxExpandedNodes = value; } }
    [JsonPropertyName("deepMaxCardBranchesPerNode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepMaxCardBranchesPerNode { get => null; init { if (!SearchMaxCardBranchesPerNode.HasValue) SearchMaxCardBranchesPerNode = value; } }
    [JsonPropertyName("deepMaxPileChoiceBranchesPerAction"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepMaxPileChoiceBranchesPerAction { get => null; init { if (!SearchMaxPileChoiceBranchesPerAction.HasValue) SearchMaxPileChoiceBranchesPerAction = value; } }
    [JsonPropertyName("deepMaxHandChoiceBranchesPerAction"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyDeepMaxHandChoiceBranchesPerAction { get => null; init { if (!SearchMaxHandChoiceBranchesPerAction.HasValue) SearchMaxHandChoiceBranchesPerAction = value; } }
    public bool SolverDisabled { get; init; }
    public bool AutomaticCalculationEnabled { get; init; } = true;
    public bool UseRustCombatKernel
    {
        get => false;
        init { }
    }
    public bool AutoEnableFullAuto { get; init; }
    public bool OnlineStatisticsEnabled { get; init; } = true;
    public bool StopFullAutoOnCombatEnd { get; init; }
    public bool StopFullAutoOnDeathTurn { get; init; } = true;
    public bool StopFullAutoOnWorseRecalculation { get; init; } = true;
    public bool EnableDetailedDiagnosticLogs { get; init; }
    public bool RetainAllCombatLogs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowBattleDamagePerformanceHint { get; init; }
    public bool ShowActTransitionBossHpStrategyHint { get; init; } = true;
    public bool ShowFinalBossHpStrategyHint { get; init; } = true;
    public bool ShowSpeedXWarning { get; init; } = true;
    public bool SearchCompletionNotificationsEnabled { get; init; } = true;
    public SolverSearchCompletionNotificationMode SearchCompletionNotificationMode { get; init; }
        = SolverSearchCompletionNotificationMode.OnlyWhenGameInBackground;
    [JsonIgnore]
    public SolverPotionPolicy PotionPolicy { get; init; } = SolverPotionPolicy.Smart;
    public PersistedPotionDirective[] PotionDirectives { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? PotionHpThresholdOverrides { get; init; }
    public bool PredictPotionReward { get; init; }
    public bool RelicStrategyEnabled { get; init; } = true;
    public RelicCounterRule[] RelicCounterRules { get; init; } = [];
    public GrowthValues GrowthBudgets { get; init; }
    public int? BrightestFlameMaxHpLossLimit { get; init; }
    /// <summary>
    /// 不考虑局外收益。打开后搜索既不为金币、永久升级这类战斗外收益付出任何血量，也不再用它们
    /// 在 Beam 里保留路线；最终选择里的字典序位置不变，所以白拿的收益照样拿。
    /// </summary>
    public bool IgnoreLongTermRewards { get; init; }
    public BossHpStrategy ActTransitionBossHpStrategy { get; init; } = BossHpStrategy.ProgressionFirst;
    public BossHpStrategy FinalBossHpStrategy { get; init; } = BossHpStrategy.ProgressionFirst;
    public int AcceptableBattleHpLoss { get; init; }
    public bool StopAtAcceptableBattleHpLoss { get; init; } = true;
    public int PerformanceMigrationVersion { get; init; }
    public int MaxCombatSolveSeconds { get; init; } = SolverSettings.DefaultMaxCombatSolveSeconds;
    [JsonIgnore]
    public int? LiveNormalMaxCombatSolveSeconds { get; init; }
    [JsonIgnore]
    public int? LiveEliteMaxCombatSolveSeconds { get; init; }
    [JsonIgnore]
    public int? LiveBossMaxCombatSolveSeconds { get; init; }
    [JsonIgnore]
    public int LiveBossUnwonExtendMaxSeconds { get; init; }
    [JsonIgnore]
    public int LiveEliteUnwonExtendMaxSeconds { get; init; }
    [JsonIgnore]
    public bool LiveHallwayEarlyStopEnabled { get; init; }
    [JsonIgnore]
    public int LiveNormalEarlyStopHpLoss { get; init; }
    [JsonIgnore]
    public double LiveNormalEarlyStopMinSeconds { get; init; }
    [JsonIgnore]
    public double LiveNormalWinStagnationSeconds { get; init; }
    [JsonIgnore]
    public double LiveEliteWinStagnationSeconds { get; init; }
    [JsonIgnore]
    public double LiveBossWinStagnationSeconds { get; init; }
    [JsonIgnore]
    public double LivePaidPotionStagnationMultiplier { get; init; } = 1.5d;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SolverPerformancePreset? PerformancePreset { get; init; }
    public int? SearchMaxDegreeOfParallelism { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SearchTimeLimitSeconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchBeamWidth { get; init; }
    // Legacy split fields are read for migration; new writes omit retired budget fields.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchPotionFreeBeamWidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchPotionBeamWidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchMaxExpandedNodes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchMaxCardBranchesPerNode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchMaxPileChoiceBranchesPerAction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SearchMaxHandChoiceBranchesPerAction { get; init; }
    public SolverDeploymentFastMode DeploymentFastMode { get; init; } = SolverDeploymentFastMode.FollowGame;
    public double? DeploymentInterActionDelaySeconds { get; init; }
    public float? OverlayPositionX { get; init; }
    public float? OverlayPositionY { get; init; }
    public float? OverlayWidth { get; init; } = 1200f;
    public float? OverlayHeight { get; init; } = 700f;
    public string? ReporterContactQq { get; init; }
    public SolverOverlayTheme OverlayTheme { get; init; } = SolverOverlayTheme.Dark;
    public float OverlayOpacity { get; init; } = 0.65f;
}

internal sealed record SolverSettingsSnapshot(
    bool SolverDisabled,
    bool StopFullAutoOnCombatEnd,
    bool StopFullAutoOnDeathTurn,
    bool StopFullAutoOnWorseRecalculation,
    bool EnableDetailedDiagnosticLogs,
    SolverPotionPolicy PotionPolicy,
    BossHpStrategy ActTransitionBossHpStrategy,
    BossHpStrategy FinalBossHpStrategy,
    int AcceptableBattleHpLoss,
    int SearchMaxDegreeOfParallelism,
    SolverSearchProfile Profile,
    SolverDeploymentFastMode DeploymentFastMode,
    double DeploymentInterActionDelaySeconds)
{
    public bool StopAtAcceptableBattleHpLoss { get; init; } = true;
    public bool RelicStrategyEnabled { get; init; }
    public RelicCounterRule[] RelicCounterRules { get; init; } = [];
    public GrowthValues GrowthBudgets { get; init; }
    public int? BrightestFlameMaxHpLossLimit { get; init; }
    public bool IgnoreLongTermRewards { get; init; }
    public bool PredictPotionReward { get; init; }
    public PotionHpThresholds PotionThresholds { get; init; } = PotionHpThresholds.Default;
    public int MaxCombatSolveSeconds { get; init; } = SolverSettings.DefaultMaxCombatSolveSeconds;
    public int? LiveNormalMaxCombatSolveSeconds { get; init; }
    public int? LiveEliteMaxCombatSolveSeconds { get; init; }
    public int? LiveBossMaxCombatSolveSeconds { get; init; }
    public int LiveBossUnwonExtendMaxSeconds { get; init; }
    public int LiveEliteUnwonExtendMaxSeconds { get; init; }
    public bool LiveHallwayEarlyStopEnabled { get; init; }
    public int LiveNormalEarlyStopHpLoss { get; init; }
    public double LiveNormalEarlyStopMinSeconds { get; init; }
    public double LiveNormalWinStagnationSeconds { get; init; }
    public double LiveEliteWinStagnationSeconds { get; init; }
    public double LiveBossWinStagnationSeconds { get; init; }
    public double LivePaidPotionStagnationMultiplier { get; init; } = 1.5d;
    public bool AdaptiveEscalationEnabled { get; init; } = true;
    public bool UseRustCombatKernel
    {
        get => false;
        init { }
    }
}

internal static class SolverSettings
{
    public const int MinimumMaxCombatSolveSeconds = (int)SearchPolicySnapshot.MinMaxCombatSolveSeconds;
    public const int MaximumMaxCombatSolveSeconds = (int)SearchPolicySnapshot.MaxMaxCombatSolveSeconds;
    public const int DefaultMaxCombatSolveSeconds = (int)SearchPolicySnapshot.DefaultMaxCombatSolveSeconds;
    public const int MaximumAcceptableBattleHpLoss = 100_000;
    public const float MinimumOverlayWidth = 400f;
    public const float MinimumOverlayHeight = 300f;
    public const float MaximumOverlaySize = 100_000f;
    internal const int CurrentPerformanceMigrationVersion = 251;
    internal static bool IsRustCombatKernelEnabled => false;
    private static readonly SolverPerformanceValues LowPerformance = new(
        new SolverSearchProfile(
            BeamWidth: 45,
            MaxExpandedNodes: 60_000,
            MaxCardBranchesPerNode: 24,
            MaxPileChoiceBranchesPerAction: 12,
            MaxHandChoiceBranchesPerAction: 16,
            SoftTimeBudgetMilliseconds: 60_000));
    private static SolverPerformanceValues MediumPerformance => new(
        SolverSearchProfile.Default);
    private static readonly SolverPerformanceValues HighPerformance = new(
        new SolverSearchProfile(
            BeamWidth: 90,
            MaxExpandedNodes: 250_000,
            MaxCardBranchesPerNode: 48,
            MaxPileChoiceBranchesPerAction: 28,
            MaxHandChoiceBranchesPerAction: 36,
            SoftTimeBudgetMilliseconds: 180_000));
    private static readonly SolverPerformanceValues VeryHighPerformance = new(
        new SolverSearchProfile(
            BeamWidth: 135,
            MaxExpandedNodes: 500_000,
            MaxCardBranchesPerNode: 72,
            MaxPileChoiceBranchesPerAction: 42,
            MaxHandChoiceBranchesPerAction: 54,
            SoftTimeBudgetMilliseconds: 300_000));
    private const string SettingsUri = "user://combat_solver_settings.json";
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private static SolverSettingsData _current = new();

    public static SolverSettingsData Current
    {
        get
        {
            lock (Sync)
                return _current;
        }
    }

    internal static byte[] CaptureSerializedSettings()
    {
        lock (Sync)
            return JsonSerializer.SerializeToUtf8Bytes(_current, JsonOptions);
    }

    public static void Load()
    {
        string path = ProjectSettings.GlobalizePath(SettingsUri);
        bool persisted = File.Exists(path);
        string? rawJson = persisted ? File.ReadAllText(path) : null;
        SolverSettingsData loaded = persisted
            ? JsonSerializer.Deserialize<SolverSettingsData>(rawJson!, JsonOptions)
                ?? throw new InvalidDataException("CombatSolver settings file contained null.")
            : new SolverSettingsData();
        SolverSettingsData migrated = ApplyCurrentPerformanceMigration(loaded);
        Validate(migrated);
        bool hadEnabledRustFlag = persisted && RawJsonHasEnabledRustCombatKernel(rawJson!);
        lock (Sync)
        {
            _current = migrated;
            if (!persisted || migrated != loaded || hadEnabledRustFlag)
                SaveLocked(migrated);
        }
        SolverSettingsSnapshot effective = Capture();
        int activeRelicCounterRules = effective.RelicCounterRules.Count(static rule => rule.Enabled);
        Entry.Logger.Info(
            $"[CombatSolver/Test] SETTINGS_LOADED persisted={persisted} " +
            $"automatic_calculation={migrated.AutomaticCalculationEnabled.ToString().ToLowerInvariant()} " +
            $"performance_migration={loaded.PerformanceMigrationVersion}->{migrated.PerformanceMigrationVersion} " +
            $"solver_disabled={migrated.SolverDisabled} " +
            $"stop_on_combat_end={migrated.StopFullAutoOnCombatEnd} " +
            $"stop_on_death_turn={migrated.StopFullAutoOnDeathTurn} " +
            $"stop_on_worse_recalculation={migrated.StopFullAutoOnWorseRecalculation} " +
            $"detailed_diagnostic_logs={migrated.EnableDetailedDiagnosticLogs} " +
            $"retain_all_combat_logs={migrated.RetainAllCombatLogs} " +
            $"show_speedx_warning={migrated.ShowSpeedXWarning} " +
            $"act_transition_boss_hp_strategy={migrated.ActTransitionBossHpStrategy} " +
            $"final_boss_hp_strategy={migrated.FinalBossHpStrategy} " +
            $"acceptable_battle_hp_loss={migrated.AcceptableBattleHpLoss} " +
            $"search_notifications_enabled={migrated.SearchCompletionNotificationsEnabled} " +
            $"search_notification_mode={migrated.SearchCompletionNotificationMode} " +
            $"potion_policy={migrated.PotionPolicy} " +
            $"potion_directives={migrated.PotionDirectives.Length} " +
            $"potion_threshold_overrides={effective.PotionThresholds.Count} " +
            $"relic_strategy_enabled={migrated.RelicStrategyEnabled.ToString().ToLowerInvariant()} " +
            $"active_relic_counter_rules={activeRelicCounterRules} " +
            $"growth_budgets={FormatGrowthBudgetsSummary(migrated.GrowthBudgets)} " +
            $"ignore_long_term_rewards={migrated.IgnoreLongTermRewards.ToString().ToLowerInvariant()} " +
            $"brightest_flame_max_hp_loss_limit={migrated.BrightestFlameMaxHpLossLimit?.ToString() ?? "-"} " +
            $"max_combat_solve_seconds={effective.MaxCombatSolveSeconds} " +
            $"use_rust_combat_kernel={migrated.UseRustCombatKernel} " +
            $"max_dop={effective.SearchMaxDegreeOfParallelism} " +
            $"search_budget_ms={effective.Profile.SoftTimeBudgetMilliseconds} " +
            $"deployment_fast_mode={migrated.DeploymentFastMode} " +
            $"deployment_delay_seconds={migrated.DeploymentInterActionDelaySeconds ?? 0d:0.###} " +
            $"overlay_theme={migrated.OverlayTheme} " +
            $"overlay_opacity={migrated.OverlayOpacity:0.##}");
    }

    private static string FormatGrowthBudgetsSummary(GrowthValues budgets)
    {
        if (!budgets.IsEnabled)
            return "-";
        List<string> parts = [];
        foreach (GrowthSource source in Enum.GetValues<GrowthSource>())
        {
            int value = budgets.Get(source);
            if (value > 0)
                parts.Add($"{source}={value}");
        }
        foreach (KeyValuePair<string, int> entry in budgets.Extras.Entries)
        {
            if (entry.Value > 0)
                parts.Add($"{entry.Key}={entry.Value}");
        }
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }

    public static SolverSettingsSnapshot Capture()
    {
        SolverSettingsData data = Current;
        SolverPerformanceValues performance = ResolvePerformanceValues(data);
        SolverSearchProfile profile = performance.Profile;
        return new SolverSettingsSnapshot(
            data.SolverDisabled,
            data.StopFullAutoOnCombatEnd,
            data.StopFullAutoOnDeathTurn,
            data.StopFullAutoOnWorseRecalculation,
            data.EnableDetailedDiagnosticLogs,
            data.PotionPolicy,
            data.ActTransitionBossHpStrategy,
            data.FinalBossHpStrategy,
            data.AcceptableBattleHpLoss,
            data.SearchMaxDegreeOfParallelism
                ?? SolverWeights.DefaultSearchMaxDegreeOfParallelism,
            profile,
            data.DeploymentFastMode,
            data.DeploymentInterActionDelaySeconds ?? 0d)
        {
            GrowthBudgets = data.GrowthBudgets,
            RelicStrategyEnabled = data.RelicStrategyEnabled,
            RelicCounterRules = RelicCounterPolicy.ValidateAndCopy(data.RelicCounterRules),
            StopAtAcceptableBattleHpLoss = data.StopAtAcceptableBattleHpLoss,
            BrightestFlameMaxHpLossLimit = data.BrightestFlameMaxHpLossLimit,
            IgnoreLongTermRewards = data.IgnoreLongTermRewards,
            PredictPotionReward = data.PredictPotionReward,
            PotionThresholds = ResolvePotionThresholds(data),
            MaxCombatSolveSeconds = data.MaxCombatSolveSeconds,
            LiveNormalMaxCombatSolveSeconds = data.LiveNormalMaxCombatSolveSeconds,
            LiveEliteMaxCombatSolveSeconds = data.LiveEliteMaxCombatSolveSeconds,
            LiveBossMaxCombatSolveSeconds = data.LiveBossMaxCombatSolveSeconds,
            LiveBossUnwonExtendMaxSeconds = data.LiveBossUnwonExtendMaxSeconds,
            LiveEliteUnwonExtendMaxSeconds = data.LiveEliteUnwonExtendMaxSeconds,
            LiveHallwayEarlyStopEnabled = data.LiveHallwayEarlyStopEnabled,
            LiveNormalEarlyStopHpLoss = data.LiveNormalEarlyStopHpLoss,
            LiveNormalEarlyStopMinSeconds = data.LiveNormalEarlyStopMinSeconds,
            LiveNormalWinStagnationSeconds = data.LiveNormalWinStagnationSeconds,
            LiveEliteWinStagnationSeconds = data.LiveEliteWinStagnationSeconds,
            LiveBossWinStagnationSeconds = data.LiveBossWinStagnationSeconds,
            LivePaidPotionStagnationMultiplier = data.LivePaidPotionStagnationMultiplier,
            AdaptiveEscalationEnabled = true,
            UseRustCombatKernel = false,
        };
    }

    public static SolverPerformancePreset ResolvePerformancePreset(SolverSettingsData data)
    {
        if (data.PerformancePreset is { } configured)
            return configured;
        if (!HasExplicitPerformanceValues(data))
            return SolverPerformancePreset.Medium;

        SolverPerformanceValues legacy = BuildCustomPerformance(data);
        if (legacy == LowPerformance)
            return SolverPerformancePreset.Low;
        if (legacy == MediumPerformance)
            return SolverPerformancePreset.Medium;
        if (legacy == HighPerformance)
            return SolverPerformancePreset.High;
        if (legacy == VeryHighPerformance)
            return SolverPerformancePreset.VeryHigh;
        return SolverPerformancePreset.Custom;
    }

    public static SolverPerformanceValues ResolvePerformanceValues(SolverSettingsData data)
    {
        if (data.PerformancePreset == null && !HasExplicitPerformanceValues(data))
        {
            return new SolverPerformanceValues(
                SolverSearchProfile.Default with
                {
                    SoftTimeBudgetMilliseconds = checked(data.MaxCombatSolveSeconds * 1000),
                });
        }
        return ResolvePerformancePreset(data) switch
        {
            SolverPerformancePreset.Low => LowPerformance,
            SolverPerformancePreset.Medium => MediumPerformance,
            SolverPerformancePreset.High => HighPerformance,
            SolverPerformancePreset.VeryHigh => VeryHighPerformance,
            SolverPerformancePreset.Custom => BuildCustomPerformance(data),
            _ => throw new ArgumentOutOfRangeException(nameof(data.PerformancePreset)),
        };
    }

    public static SolverSettingsData ApplyPerformancePreset(
        SolverSettingsData data,
        SolverPerformancePreset preset)
    {
        SolverPerformanceValues values = preset == SolverPerformancePreset.Custom
            ? ResolvePerformanceValues(data)
            : preset switch
            {
                SolverPerformancePreset.Low => LowPerformance,
                SolverPerformancePreset.Medium => MediumPerformance,
                SolverPerformancePreset.High => HighPerformance,
                SolverPerformancePreset.VeryHigh => VeryHighPerformance,
                _ => throw new ArgumentOutOfRangeException(nameof(preset)),
            };
        return data with
        {
            PerformancePreset = preset,
            SearchTimeLimitSeconds = values.Profile.SoftTimeBudgetMilliseconds / 1000d,
            SearchBeamWidth = values.Profile.BeamWidth,
            SearchPotionFreeBeamWidth = null,
            SearchPotionBeamWidth = null,
            SearchMaxExpandedNodes = values.Profile.MaxExpandedNodes,
            SearchMaxCardBranchesPerNode = values.Profile.MaxCardBranchesPerNode,
            SearchMaxPileChoiceBranchesPerAction = values.Profile.MaxPileChoiceBranchesPerAction,
            SearchMaxHandChoiceBranchesPerAction = values.Profile.MaxHandChoiceBranchesPerAction,
        };
    }

    public static void Update(SolverSettingsData data)
    {
        Validate(data);
        lock (Sync)
        {
            _current = data;
            SaveLocked(data);
        }
    }

    public static PotionHpThresholds ResolvePotionThresholds(SolverSettingsData data)
        => PotionHpThresholds.FromDictionary(data.PotionHpThresholdOverrides);

    public static SolverSettingsData ApplyPotionThresholdOverride(
        SolverSettingsData data,
        string potionId,
        int? thresholdHp)
    {
        if (string.IsNullOrWhiteSpace(potionId))
            throw new ArgumentException("Potion ID must not be empty.", nameof(potionId));

        PotionHpThresholds current = ResolvePotionThresholds(data);
        PotionHpThresholds updated = thresholdHp is { } value
            ? current.WithOverride(potionId, value)
            : current.WithoutOverride(potionId);
        if (updated == current)
            return data;
        return data with
        {
            PotionHpThresholdOverrides = updated.ToDictionary(),
        };
    }

    public static SolverSettingsData ClearAllPotionThresholdOverrides(SolverSettingsData data)
        => ResolvePotionThresholds(data).IsEmpty
            ? data
            : data with { PotionHpThresholdOverrides = null };

    public static SolverPotionDirective ResolvePotionDirective(int slot, string potionId)
    {
        foreach (PersistedPotionDirective directive in Current.PotionDirectives)
        {
            if (directive.Slot == slot
                && string.Equals(directive.PotionId, potionId, StringComparison.Ordinal))
            {
                return directive.Directive;
            }
        }
        return SolverPotionDirective.Smart;
    }

    public static SolverSettingsData ApplyPotionDirective(
        SolverSettingsData data,
        int slot,
        string potionId,
        SolverPotionDirective directive)
    {
        if (slot < 0)
            throw new ArgumentOutOfRangeException(nameof(slot));
        if (string.IsNullOrWhiteSpace(potionId))
            throw new ArgumentException("Potion ID must not be empty.", nameof(potionId));
        if (!Enum.IsDefined(directive))
            throw new ArgumentOutOfRangeException(nameof(directive));

        List<PersistedPotionDirective> directives = data.PotionDirectives
            .Where(item => item.Slot != slot)
            .ToList();
        if (directive != SolverPotionDirective.Smart)
            directives.Add(new PersistedPotionDirective(slot, potionId, directive));
        return data with
        {
            PotionDirectives = directives
                .OrderBy(item => item.Slot)
                .ThenBy(item => item.PotionId, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    internal static SolverSettingsData ApplyPotionPreset(
        SolverSettingsData data,
        IReadOnlyList<PotionSlotDirective> potions,
        PotionStrategyPreset preset)
    {
        if (!Enum.IsDefined(preset))
            throw new ArgumentOutOfRangeException(nameof(preset));
        SolverSettingsData updated = data;
        foreach (PotionSlotDirective potion in potions)
        {
            SolverPotionDirective directive = preset switch
            {
                PotionStrategyPreset.AllSmart => SolverPotionDirective.Smart,
                PotionStrategyPreset.AllProtected => SolverPotionDirective.Disabled,
                PotionStrategyPreset.AllForced => SolverPotionDirective.Force,
                PotionStrategyPreset.OnlyForced when potion.Directive == SolverPotionDirective.Force
                    => SolverPotionDirective.Force,
                PotionStrategyPreset.OnlyForced => SolverPotionDirective.Disabled,
                _ => throw new ArgumentOutOfRangeException(nameof(preset)),
            };
            updated = ApplyPotionDirective(updated, potion.Slot, potion.PotionId, directive);
        }
        return updated;
    }

    internal static void ApplyForTesting(SolverSettingsData data)
    {
        Validate(data);
        lock (Sync)
            _current = data;
    }

    internal static void ApplyInMemoryOverride(SolverSettingsData data)
    {
        Validate(data);
        lock (Sync)
            _current = data;
    }

    internal static SolverSettingsData CreateLiveDefaults() => CreateCurrentDefaults();

    internal static SolverSettingsData RoundTripForTesting(SolverSettingsData data)
        => JsonSerializer.Deserialize<SolverSettingsData>(
               JsonSerializer.Serialize(data, JsonOptions),
               JsonOptions)
           ?? throw new InvalidDataException("CombatSolver settings round-trip returned null.");

    internal static SolverSettingsData DeserializeForTesting(string json)
        => JsonSerializer.Deserialize<SolverSettingsData>(json, JsonOptions)
           ?? throw new InvalidDataException("CombatSolver settings test JSON returned null.");

    public static void ResetToDefaults() => Update(CreateCurrentDefaults());

    internal static SolverSettingsData ApplyCurrentPerformanceMigrationForTesting(
        SolverSettingsData data)
        => ApplyCurrentPerformanceMigration(data);

    public static Vector2? OverlayPosition
    {
        get
        {
            SolverSettingsData data = Current;
            return data.OverlayPositionX is { } x && data.OverlayPositionY is { } y
                ? new Vector2(x, y)
                : null;
        }
    }

    public static void SetOverlayPosition(Vector2 position)
        => Update(Current with
        {
            OverlayPositionX = position.X,
            OverlayPositionY = position.Y,
        });

    public static Vector2? OverlaySize
    {
        get
        {
            SolverSettingsData data = Current;
            return data.OverlayWidth is { } width && data.OverlayHeight is { } height
                ? new Vector2(width, height)
                : null;
        }
    }

    public static void SetOverlayBounds(Vector2 position, Vector2 size)
        => Update(Current with
        {
            OverlayPositionX = position.X,
            OverlayPositionY = position.Y,
            OverlayWidth = size.X,
            OverlayHeight = size.Y,
        });

    public static string FormatSeconds(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static void SaveLocked(SolverSettingsData data)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        string path = ProjectSettings.GlobalizePath(SettingsUri);
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("CombatSolver settings path has no directory.");
        Directory.CreateDirectory(directory);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(data, JsonOptions));
        File.Move(temporary, path, true);
        Entry.Logger.Info("[CombatSolver/Test] SETTINGS_SAVED");
    }

    private static void Validate(SolverSettingsData data)
    {
        _ = RelicCounterPolicy.ValidateAndCopy(data.RelicCounterRules);
        if (data.PerformanceMigrationVersion < 0)
            throw new InvalidDataException("PerformanceMigrationVersion must be non-negative.");
        ValidateRange(
            data.MaxCombatSolveSeconds,
            MinimumMaxCombatSolveSeconds,
            MaximumMaxCombatSolveSeconds,
            nameof(data.MaxCombatSolveSeconds));
        ValidateRange(
            data.LiveNormalMaxCombatSolveSeconds,
            MinimumMaxCombatSolveSeconds,
            MaximumMaxCombatSolveSeconds,
            nameof(data.LiveNormalMaxCombatSolveSeconds));
        ValidateRange(
            data.LiveEliteMaxCombatSolveSeconds,
            MinimumMaxCombatSolveSeconds,
            MaximumMaxCombatSolveSeconds,
            nameof(data.LiveEliteMaxCombatSolveSeconds));
        ValidateRange(
            data.LiveBossMaxCombatSolveSeconds,
            MinimumMaxCombatSolveSeconds,
            MaximumMaxCombatSolveSeconds,
            nameof(data.LiveBossMaxCombatSolveSeconds));
        ValidateRange(
            data.LiveBossUnwonExtendMaxSeconds,
            0,
            MaximumMaxCombatSolveSeconds,
            nameof(data.LiveBossUnwonExtendMaxSeconds));
        ValidateRange(
            data.LiveEliteUnwonExtendMaxSeconds,
            0,
            MaximumMaxCombatSolveSeconds,
            nameof(data.LiveEliteUnwonExtendMaxSeconds));
        ValidateRange(
            data.LiveNormalEarlyStopHpLoss,
            0,
            100,
            nameof(data.LiveNormalEarlyStopHpLoss));
        ValidateRange(
            data.LiveNormalEarlyStopMinSeconds,
            0d,
            60d,
            nameof(data.LiveNormalEarlyStopMinSeconds));
        ValidateRange(
            data.LiveNormalWinStagnationSeconds,
            0d,
            60d,
            nameof(data.LiveNormalWinStagnationSeconds));
        ValidateRange(
            data.LiveEliteWinStagnationSeconds,
            0d,
            120d,
            nameof(data.LiveEliteWinStagnationSeconds));
        ValidateRange(
            data.LiveBossWinStagnationSeconds,
            0d,
            300d,
            nameof(data.LiveBossWinStagnationSeconds));
        ValidateRange(
            data.LivePaidPotionStagnationMultiplier,
            1.0d,
            3.0d,
            nameof(data.LivePaidPotionStagnationMultiplier));
        ValidateRange(data.SearchTimeLimitSeconds, 0.1d, 600d, nameof(data.SearchTimeLimitSeconds));
        ValidateRange(
            data.SearchMaxDegreeOfParallelism,
            1,
            HotSearchConstants.MaximumSearchMaxDegreeOfParallelism,
            nameof(data.SearchMaxDegreeOfParallelism));
        ValidateRange(data.SearchBeamWidth, 1, 512, nameof(data.SearchBeamWidth));
        ValidateRange(data.SearchPotionFreeBeamWidth, 1, 256, nameof(data.SearchPotionFreeBeamWidth));
        ValidateRange(data.SearchPotionBeamWidth, 1, 256, nameof(data.SearchPotionBeamWidth));
        ValidateMinimum(data.SearchMaxExpandedNodes, 100, nameof(data.SearchMaxExpandedNodes));
        ValidateRange(data.SearchMaxCardBranchesPerNode, 1, 100, nameof(data.SearchMaxCardBranchesPerNode));
        ValidateRange(data.SearchMaxPileChoiceBranchesPerAction, 1, 100,
            nameof(data.SearchMaxPileChoiceBranchesPerAction));
        ValidateRange(data.SearchMaxHandChoiceBranchesPerAction, 1, 100,
            nameof(data.SearchMaxHandChoiceBranchesPerAction));
        if (!Enum.IsDefined(data.DeploymentFastMode))
            throw new InvalidDataException($"Unknown deployment fast mode {data.DeploymentFastMode}.");
        if (!Enum.IsDefined(data.SearchCompletionNotificationMode))
        {
            throw new InvalidDataException(
                $"Unknown search completion notification mode {data.SearchCompletionNotificationMode}.");
        }
        if (!Enum.IsDefined(data.PotionPolicy))
            throw new InvalidDataException($"Unknown potion policy {data.PotionPolicy}.");
        PotionHpThresholds.ValidateDictionary(data.PotionHpThresholdOverrides);
        if (!Enum.IsDefined(data.ActTransitionBossHpStrategy))
        {
            throw new InvalidDataException(
                $"Unknown act transition boss HP strategy {data.ActTransitionBossHpStrategy}.");
        }
        if (!Enum.IsDefined(data.FinalBossHpStrategy))
            throw new InvalidDataException($"Unknown final boss HP strategy {data.FinalBossHpStrategy}.");
        if (data.AcceptableBattleHpLoss < 0
            || data.AcceptableBattleHpLoss > MaximumAcceptableBattleHpLoss)
        {
            throw new InvalidDataException(
                $"{nameof(data.AcceptableBattleHpLoss)} must be between 0 and {MaximumAcceptableBattleHpLoss}.");
        }
        data.GrowthBudgets.ValidateBudgets();
        if (data.BrightestFlameMaxHpLossLimit is < 0 or > 1000)
            throw new InvalidDataException("BrightestFlame maximum HP loss limit must be in 0..1000.");
        HashSet<(int Slot, string PotionId)> potionDirectiveKeys = [];
        foreach (PersistedPotionDirective directive in data.PotionDirectives)
        {
            if (directive.Slot < 0)
                throw new InvalidDataException("Potion directive slot must be non-negative.");
            if (string.IsNullOrWhiteSpace(directive.PotionId))
                throw new InvalidDataException("Potion directive ID must not be empty.");
            if (!Enum.IsDefined(directive.Directive))
                throw new InvalidDataException($"Unknown potion directive {directive.Directive}.");
            if (!potionDirectiveKeys.Add((directive.Slot, directive.PotionId)))
            {
                throw new InvalidDataException(
                    $"Duplicate potion directive {directive.PotionId}@{directive.Slot}.");
            }
        }
        ValidateRange(data.DeploymentInterActionDelaySeconds, 0d, 3d,
            nameof(data.DeploymentInterActionDelaySeconds));
        if (data.PerformancePreset is { } performancePreset && !Enum.IsDefined(performancePreset))
            throw new InvalidDataException($"Unknown performance preset {performancePreset}.");
        if (data.OverlayPositionX.HasValue != data.OverlayPositionY.HasValue)
            throw new InvalidDataException("OverlayPositionX and OverlayPositionY must both be set or both be null.");
        ValidateRange(data.OverlayPositionX, -100_000f, 100_000f, nameof(data.OverlayPositionX));
        ValidateRange(data.OverlayPositionY, -100_000f, 100_000f, nameof(data.OverlayPositionY));
        if (data.OverlayWidth.HasValue != data.OverlayHeight.HasValue)
            throw new InvalidDataException("OverlayWidth and OverlayHeight must both be set or both be null.");
        ValidateRange(
            data.OverlayWidth,
            MinimumOverlayWidth,
            MaximumOverlaySize,
            nameof(data.OverlayWidth));
        ValidateRange(
            data.OverlayHeight,
            MinimumOverlayHeight,
            MaximumOverlaySize,
            nameof(data.OverlayHeight));
        if (!Enum.IsDefined(data.OverlayTheme))
            throw new InvalidDataException($"Unknown overlay theme {data.OverlayTheme}.");
        ValidateRange(data.OverlayOpacity, 0.25f, 1f, nameof(data.OverlayOpacity));
        if (data.ReporterContactQq is { Length: > 64 })
            throw new InvalidDataException($"{nameof(data.ReporterContactQq)} must be at most 64 characters.");
    }

    private static void ValidateRange(double? value, double minimum, double maximum, string name)
    {
        if (value is { } actual && (!double.IsFinite(actual) || actual < minimum || actual > maximum))
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
    }

    private static void ValidateRange(int? value, int minimum, int maximum, string name)
    {
        if (value is { } actual && (actual < minimum || actual > maximum))
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
    }

    private static void ValidateMinimum(int? value, int minimum, string name)
    {
        if (value is { } actual && actual < minimum)
            throw new InvalidDataException($"{name} must be at least {minimum}.");
    }

    private static void ValidateRange(float? value, float minimum, float maximum, string name)
    {
        if (value is { } actual && (actual < minimum || actual > maximum || float.IsNaN(actual)))
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
    }

    private static int ResolveBeamWidth(
        int? unified,
        int? legacyPotionFree,
        int? legacyPotion,
        int currentDefault,
        int legacyPotionFreeDefault,
        int legacyPotionDefault)
    {
        if (unified is { } configured)
            return configured;
        if (!legacyPotionFree.HasValue && !legacyPotion.HasValue)
            return currentDefault;
        return checked(
            (legacyPotionFree ?? legacyPotionFreeDefault)
            + (legacyPotion ?? legacyPotionDefault));
    }

    private static SolverSettingsData CreateCurrentDefaults()
        => ApplyCurrentPerformanceMigration(new SolverSettingsData());

    private static bool RawJsonHasEnabledRustCombatKernel(string rawJson)
    {
        using JsonDocument document = JsonDocument.Parse(rawJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return false;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "useRustCombatKernel", StringComparison.Ordinal)
                && property.Value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }
        return false;
    }

    private static SolverSettingsData ApplyCurrentPerformanceMigration(SolverSettingsData data)
    {
        int initialVersion = data.PerformanceMigrationVersion;
        if (initialVersion >= CurrentPerformanceMigrationVersion)
            return data with { UseRustCombatKernel = false };

        if (initialVersion < 248)
        {
            int solveSeconds = initialVersion == 247
                && data.MaxCombatSolveSeconds == 4
                    ? DefaultMaxCombatSolveSeconds
                    : data.MaxCombatSolveSeconds is >= MinimumMaxCombatSolveSeconds
                      and <= MaximumMaxCombatSolveSeconds
                        ? data.MaxCombatSolveSeconds
                        : DefaultMaxCombatSolveSeconds;
            data = data with
            {
                MaxCombatSolveSeconds = solveSeconds,
                PerformancePreset = null,
                SearchTimeLimitSeconds = null,
                SearchBeamWidth = null,
                SearchPotionFreeBeamWidth = null,
                SearchPotionBeamWidth = null,
                SearchMaxExpandedNodes = null,
                SearchMaxCardBranchesPerNode = null,
                SearchMaxPileChoiceBranchesPerAction = null,
                SearchMaxHandChoiceBranchesPerAction = null,
                ShowBattleDamagePerformanceHint = false,
            };
        }

        if (initialVersion is 248 or 249 && data.MaxCombatSolveSeconds == 30)
            data = data with { MaxCombatSolveSeconds = DefaultMaxCombatSolveSeconds };

        return data with
        {
            PerformanceMigrationVersion = CurrentPerformanceMigrationVersion,
            UseRustCombatKernel = false,
        };
    }

    private static SolverPerformanceValues BuildCustomPerformance(SolverSettingsData data)
    {
        SolverSearchProfile profile = MediumPerformance.Profile with
        {
            BeamWidth = ResolveBeamWidth(
                data.SearchBeamWidth,
                data.SearchPotionFreeBeamWidth,
                data.SearchPotionBeamWidth,
                MediumPerformance.Profile.BeamWidth,
                legacyPotionFreeDefault: 22,
                legacyPotionDefault: 7),
            MaxExpandedNodes = data.SearchMaxExpandedNodes ?? MediumPerformance.Profile.MaxExpandedNodes,
            MaxCardBranchesPerNode = data.SearchMaxCardBranchesPerNode
                ?? MediumPerformance.Profile.MaxCardBranchesPerNode,
            MaxPileChoiceBranchesPerAction = data.SearchMaxPileChoiceBranchesPerAction
                ?? MediumPerformance.Profile.MaxPileChoiceBranchesPerAction,
            MaxHandChoiceBranchesPerAction = data.SearchMaxHandChoiceBranchesPerAction
                ?? MediumPerformance.Profile.MaxHandChoiceBranchesPerAction,
            SoftTimeBudgetMilliseconds = data.SearchTimeLimitSeconds is { } deepSeconds
                ? checked((int)Math.Round(deepSeconds * 1000d, MidpointRounding.AwayFromZero))
                : MediumPerformance.Profile.SoftTimeBudgetMilliseconds,
        };
        return new SolverPerformanceValues(profile);
    }

    private static bool HasExplicitPerformanceValues(SolverSettingsData data)
        => data.SearchTimeLimitSeconds.HasValue
            || data.SearchBeamWidth.HasValue
            || data.SearchPotionFreeBeamWidth.HasValue
            || data.SearchPotionBeamWidth.HasValue
            || data.SearchMaxExpandedNodes.HasValue
            || data.SearchMaxCardBranchesPerNode.HasValue
            || data.SearchMaxPileChoiceBranchesPerAction.HasValue
            || data.SearchMaxHandChoiceBranchesPerAction.HasValue;
}

using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CombatSolver.HotKernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

/// <summary>Persists value-only plans independently of a live combat's lifetime.</summary>
internal sealed class SolvedRouteCache
{
    private const int MaximumEntries = 64;
    private const int IdentitySchema = 2;
    private readonly Lazy<string> _path;

    internal SolvedRouteCache(string path)
    {
        _path = new Lazy<string>(path);
    }

    private SolvedRouteCache(Func<string> pathFactory)
    {
        _path = new Lazy<string>(pathFactory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Path => _path.Value;

    private sealed record ModIdentity(
        string? Id,
        string? Version,
        ModLoadState state,
        Guid[] Assemblies);

    private sealed record CacheIdentityPayload(
        int Schema,
        Guid Solver,
        Guid Game,
        ModIdentity[] Mods,
        string Seed,
        int CurrentActIndex,
        int TotalFloor,
        int AscensionLevel,
        HotCombatRulesSnapshot Rules,
        string? Encounter,
        string[] Modifiers,
        byte[] Native,
        string StateText,
        BattleDamageSnapshot damage,
        SolverSearchProfile Profile,
        SolverPotionPolicy PotionPolicy,
        IReadOnlyList<PotionSlotDirective> Directives,
        IReadOnlyList<KeyValuePair<string, int>> PotionThresholdOverrides,
        GrowthValues GrowthBudgets,
        IReadOnlyList<RelicCounterTarget> RelicTargets,
        bool Act3BossStrategy,
        int? BrightestFlameMaxHpLossLimit,
        IReadOnlyList<RetainCardRandomnessRule> RetainCardRandomnessRules,
        GrowthOpportunityTargets GrowthOpportunityTargets,
        bool IgnoreLongTermRewards,
        bool IncludeTurnSetup,
        SolverTheftPolicy? TheftPolicy,
        BossHpStrategy ActTransitionBossHpStrategy,
        BossHpStrategy FinalBossHpStrategy,
        int AcceptableBattleHpLoss,
        bool StopAtAcceptableBattleHpLoss,
        bool PredictPotionReward,
        bool EnableTurnBoundaryRollouts,
        int TranspositionEntryLimit,
        int TranspositionPruningDisabledMask,
        bool DetailedDiagnostics,
        int MaxDegreeOfParallelism,
        bool FixedBudget,
        int? BudgetOverrideMilliseconds,
        bool AdaptiveEscalationEnabled,
        double MaxCombatSolveSeconds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        double UnwonExtendMaxSeconds = 0d,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int? PostPassEarlyStopMaxHpLoss = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        double PostPassEarlyStopMinSeconds = 0d,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        double WinStagnationStopSeconds = 0d,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        double PaidPotionStagnationStopSeconds = 0d,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        double WinStagnationMinSeconds = 0d,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool DeterministicNodeBudgetEnabled = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool EnableDetNodeStagnation = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int DeterministicWinStagnationPasses = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int DeterministicPaidPotionStagnationPasses = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long DeterministicWinStagnationNodes = 0L,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long DeterministicPaidPotionStagnationNodes = 0L,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long DeterministicMinNodesBeforeEarlyStop = 0L,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int? DeterministicHallwayEarlyStopMaxHpLoss = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long DeterministicBaseTotalNodes = 0L,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long DeterministicUnwonExtendTotalNodes = 0L,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int DeterministicWidthCeilingOverride = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int DeterministicUnwonMemberNodeCeiling = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool DeterministicWidenUnwonOnHorizonStop = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int? DeterministicSafetyWatchdogMilliseconds = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool? EnableAnytimePortfolio = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        long? PortfolioMaxTotalExpandedNodes = null);

    private static CacheIdentityPayload BuildIdentityPayload(
        Guid solverMvid,
        Guid gameMvid,
        ModIdentity[] mods,
        string seed,
        int currentActIndex,
        int totalFloor,
        int ascensionLevel,
        HotCombatRulesSnapshot rules,
        string? encounter,
        string[] modifiers,
        byte[] native,
        string stateText,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot policy)
    {
        bool detEnabled = policy.DeterministicNodeBudgetEnabled;
        bool detStag = detEnabled && policy.EnableDetNodeStagnation;
        long detBaseNodes = detEnabled ? Math.Max(0L, policy.DeterministicBaseTotalNodes) : 0L;
        long detExtendNodes = detEnabled && detBaseNodes > 0L && policy.DeterministicUnwonExtendTotalNodes > detBaseNodes
            ? policy.DeterministicUnwonExtendTotalNodes
            : 0L;
        return new CacheIdentityPayload(
            Schema: IdentitySchema,
            Solver: solverMvid,
            Game: gameMvid,
            Mods: mods,
            Seed: seed,
            CurrentActIndex: currentActIndex,
            TotalFloor: totalFloor,
            AscensionLevel: ascensionLevel,
            Rules: rules,
            Encounter: encounter,
            Modifiers: modifiers,
            Native: native,
            StateText: stateText,
            damage: damage,
            Profile: policy.Profile,
            PotionPolicy: policy.PotionPolicy,
            Directives: policy.PotionStrategy.Directives,
            PotionThresholdOverrides: policy.PotionStrategy.Thresholds.Overrides,
            GrowthBudgets: policy.GrowthBudgets,
            RelicTargets: policy.RelicTargets,
            Act3BossStrategy: policy.Act3BossStrategy,
            BrightestFlameMaxHpLossLimit: policy.BrightestFlameMaxHpLossLimit,
            RetainCardRandomnessRules: policy.RetainCardRandomnessRules,
            GrowthOpportunityTargets: policy.GrowthOpportunityTargets,
            IgnoreLongTermRewards: policy.IgnoreLongTermRewards,
            IncludeTurnSetup: policy.IncludeTurnSetup,
            TheftPolicy: policy.TheftPolicy,
            ActTransitionBossHpStrategy: policy.ActTransitionBossHpStrategy,
            FinalBossHpStrategy: policy.FinalBossHpStrategy,
            AcceptableBattleHpLoss: policy.AcceptableBattleHpLoss,
            StopAtAcceptableBattleHpLoss: policy.StopAtAcceptableBattleHpLoss,
            PredictPotionReward: policy.PredictPotionReward,
            EnableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts,
            TranspositionEntryLimit: policy.TranspositionEntryLimit,
            TranspositionPruningDisabledMask: policy.TranspositionPruningDisabledMask,
            DetailedDiagnostics: policy.DetailedDiagnostics,
            MaxDegreeOfParallelism: policy.MaxDegreeOfParallelism,
            FixedBudget: policy.FixedBudget,
            BudgetOverrideMilliseconds: policy.BudgetOverrideMilliseconds,
            AdaptiveEscalationEnabled: policy.AdaptiveEscalationEnabled,
            MaxCombatSolveSeconds: policy.MaxCombatSolveSeconds,
            UnwonExtendMaxSeconds: policy.UnwonExtendMaxSeconds == 0d ? 0d : policy.UnwonExtendMaxSeconds,
            PostPassEarlyStopMaxHpLoss: policy.PostPassEarlyStopMaxHpLoss,
            PostPassEarlyStopMinSeconds: policy.PostPassEarlyStopMinSeconds == 0d ? 0d : policy.PostPassEarlyStopMinSeconds,
            WinStagnationStopSeconds: policy.WinStagnationStopSeconds == 0d ? 0d : policy.WinStagnationStopSeconds,
            PaidPotionStagnationStopSeconds: policy.PaidPotionStagnationStopSeconds == 0d ? 0d : policy.PaidPotionStagnationStopSeconds,
            WinStagnationMinSeconds: policy.WinStagnationMinSeconds == 0d ? 0d : policy.WinStagnationMinSeconds,
            DeterministicNodeBudgetEnabled: detEnabled,
            EnableDetNodeStagnation: detStag,
            DeterministicWinStagnationPasses: detStag ? Math.Max(0, policy.DeterministicWinStagnationPasses) : 0,
            DeterministicPaidPotionStagnationPasses: detStag ? Math.Max(0, policy.DeterministicPaidPotionStagnationPasses) : 0,
            DeterministicWinStagnationNodes: detStag ? Math.Max(0L, policy.DeterministicWinStagnationNodes) : 0L,
            DeterministicPaidPotionStagnationNodes: detStag ? Math.Max(0L, policy.DeterministicPaidPotionStagnationNodes) : 0L,
            DeterministicMinNodesBeforeEarlyStop: detEnabled ? Math.Max(0L, policy.DeterministicMinNodesBeforeEarlyStop) : 0L,
            DeterministicHallwayEarlyStopMaxHpLoss: detEnabled && policy.DeterministicHallwayEarlyStopMaxHpLoss is int hm && hm >= 0 ? hm : null,
            DeterministicBaseTotalNodes: detBaseNodes,
            DeterministicUnwonExtendTotalNodes: detExtendNodes,
            DeterministicWidthCeilingOverride: detEnabled && policy.DeterministicWidthCeilingOverride > 0 ? policy.DeterministicWidthCeilingOverride : 0,
            DeterministicUnwonMemberNodeCeiling: detEnabled && policy.DeterministicUnwonMemberNodeCeiling > 0 ? policy.DeterministicUnwonMemberNodeCeiling : 0,
            DeterministicWidenUnwonOnHorizonStop: detEnabled && policy.DeterministicWidenUnwonOnHorizonStop,
            DeterministicSafetyWatchdogMilliseconds: detEnabled && policy.DeterministicSafetyWatchdogMilliseconds is int wd && wd > 0 ? wd : null,
            EnableAnytimePortfolio: detEnabled ? policy.EnableAnytimePortfolio : null,
            PortfolioMaxTotalExpandedNodes: detEnabled ? policy.PortfolioMaxTotalExpandedNodes : null);
    }

    internal static byte[] SerializeFixedIdentityForTest(
        Guid solverMvid,
        Guid gameMvid,
        SearchPolicySnapshot policy,
        string seed = "FIXED_SEED",
        string? encounter = "TEST_ENCOUNTER")
    {
        CacheIdentityPayload payload = BuildIdentityPayload(
            solverMvid: solverMvid,
            gameMvid: gameMvid,
            mods: Array.Empty<ModIdentity>(),
            seed: seed,
            currentActIndex: 0,
            totalFloor: 1,
            ascensionLevel: 0,
            rules: new HotCombatRulesSnapshot(default, 0, 0, null),
            encounter: encounter,
            modifiers: Array.Empty<string>(),
            native: Array.Empty<byte>(),
            stateText: string.Empty,
            damage: new BattleDamageSnapshot(0, 0, 0, Array.Empty<string>(), 0),
            policy: policy);
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    internal static void WarmUpSerializer()
    {
        CacheIdentityPayload dummy = new(
            Schema: IdentitySchema,
            Solver: typeof(SolvedRouteCache).Module.ModuleVersionId,
            Game: typeof(CombatState).Module.ModuleVersionId,
            Mods: Array.Empty<ModIdentity>(),
            Seed: string.Empty,
            CurrentActIndex: 0,
            TotalFloor: 0,
            AscensionLevel: 0,
            Rules: new HotCombatRulesSnapshot(default, 0, 0, null),
            Encounter: null,
            Modifiers: Array.Empty<string>(),
            Native: Array.Empty<byte>(),
            StateText: string.Empty,
            damage: new BattleDamageSnapshot(0, 0, 0, Array.Empty<string>(), 0),
            Profile: SolverSearchProfile.Default,
            PotionPolicy: SolverPotionPolicy.Smart,
            Directives: Array.Empty<PotionSlotDirective>(),
            PotionThresholdOverrides: Array.Empty<KeyValuePair<string, int>>(),
            GrowthBudgets: default,
            RelicTargets: Array.Empty<RelicCounterTarget>(),
            Act3BossStrategy: false,
            BrightestFlameMaxHpLossLimit: null,
            RetainCardRandomnessRules: Array.Empty<RetainCardRandomnessRule>(),
            GrowthOpportunityTargets: GrowthOpportunityTargets.Empty,
            IgnoreLongTermRewards: false,
            IncludeTurnSetup: false,
            TheftPolicy: null,
            ActTransitionBossHpStrategy: BossHpStrategy.ProgressionFirst,
            FinalBossHpStrategy: BossHpStrategy.ProgressionFirst,
            AcceptableBattleHpLoss: 0,
            StopAtAcceptableBattleHpLoss: true,
            PredictPotionReward: false,
            EnableTurnBoundaryRollouts: true,
            TranspositionEntryLimit: SearchPolicySnapshot.DefaultTranspositionEntryLimit,
            TranspositionPruningDisabledMask: 0,
            DetailedDiagnostics: false,
            MaxDegreeOfParallelism: 1,
            FixedBudget: false,
            BudgetOverrideMilliseconds: null,
            AdaptiveEscalationEnabled: true,
            MaxCombatSolveSeconds: SearchPolicySnapshot.DefaultMaxCombatSolveSeconds,
            UnwonExtendMaxSeconds: 0d,
            PostPassEarlyStopMaxHpLoss: null,
            PostPassEarlyStopMinSeconds: 0d,
            WinStagnationStopSeconds: 0d,
            PaidPotionStagnationStopSeconds: 0d,
            WinStagnationMinSeconds: 0d,
            DeterministicNodeBudgetEnabled: false,
            EnableDetNodeStagnation: false,
            DeterministicWinStagnationPasses: 0,
            DeterministicPaidPotionStagnationPasses: 0,
            DeterministicWinStagnationNodes: 0L,
            DeterministicPaidPotionStagnationNodes: 0L,
            DeterministicMinNodesBeforeEarlyStop: 0L,
            DeterministicHallwayEarlyStopMaxHpLoss: null,
            DeterministicBaseTotalNodes: 0L,
            DeterministicUnwonExtendTotalNodes: 0L,
            DeterministicWidthCeilingOverride: 0,
            DeterministicUnwonMemberNodeCeiling: 0,
            DeterministicWidenUnwonOnHorizonStop: false,
            DeterministicSafetyWatchdogMilliseconds: null,
            EnableAnytimePortfolio: null,
            PortfolioMaxTotalExpandedNodes: null);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(dummy);
        _ = SHA256.HashData(bytes);
    }

    public static SolvedRouteCache? CaptureHotKernel(
        CombatState state,
        CombatRootSnapshot root,
        SearchPolicySnapshot policy,
        BattleDamageSnapshot damage)
    {
        if (policy.VerifyIncrementalSearch || policy.MeasurePhasePerformance)
            return null;

        PacketWriter writer = new() { WarnOnGrow = false };
        NetFullCombatState native = NetFullCombatState.FromRun(state.RunState, justFinishedAction: null);
        // These network sequencing counters change on reload without changing combat.
        native.nextChoiceIds.Clear();
        native.nextRewardIds.Clear();
        native.Serialize(writer);
        foreach (var player in state.Players)
            NetFullCombatState.CombatPileState.From(player.Deck).Serialize(writer);
        writer.ZeroByteRemainder();

        // Freeze all live-state and Godot-API fields on the main thread, then defer
        // JSON serialization + SHA256 hashing until Path is first read on the worker thread.
        string cacheDirectory = ProjectSettings.GlobalizePath("user://combat-solver-routes");
        CacheIdentityPayload payload = BuildIdentityPayload(
            solverMvid: typeof(SolvedRouteCache).Module.ModuleVersionId,
            gameMvid: typeof(CombatState).Module.ModuleVersionId,
            mods: ModManager.Mods.Select(mod => new ModIdentity(
                mod.manifest?.id,
                mod.version?.ToString(),
                mod.state,
                mod.assemblies.Select(assembly => assembly.ManifestModule.ModuleVersionId).ToArray())).ToArray(),
            seed: state.RunState.Rng.StringSeed,
            currentActIndex: state.RunState.CurrentActIndex,
            totalFloor: state.RunState.TotalFloor,
            ascensionLevel: state.RunState.AscensionLevel,
            rules: root.Rules,
            encounter: state.Encounter?.Id.Entry,
            modifiers: state.Modifiers.Select(modifier => modifier.Id.Entry).ToArray(),
            native: writer.Buffer.AsSpan(0, writer.BytePosition).ToArray(),
            stateText: root.ContinuationStamp.StateText,
            damage: damage,
            policy: policy);

        return new SolvedRouteCache(() =>
        {
            byte[] identity = JsonSerializer.SerializeToUtf8Bytes(payload);
            string key = Convert.ToHexString(SHA256.HashData(identity));
            return System.IO.Path.Combine(cacheDirectory, key + ".json");
        });
    }

    // 缓存是可选功能：读不出来按未命中处理，坏文件改名留作诊断，搜索照常进行。
    public SolverResult? Read(IntentForecast currentForecast)
        => AncillaryWork.Try("READ_FAILED", () => ReadCore(currentForecast), Log);

    private SolverResult? ReadCore(IntentForecast currentForecast)
    {
        if (!File.Exists(Path))
            return null;
        try
        {
            using FileStream stream = File.OpenRead(Path);
            SolverResult result = JsonSerializer.Deserialize<SolverResult>(stream, Options(currentForecast))
                ?? throw new InvalidDataException($"Empty solved route: {Path}");
            if (!result.TryValidateTurnOutcomes(out string? failure))
            {
                Log($"INCOMPLETE_TURN_OUTCOMES path={Path} reason={failure}");
                return null;
            }
            result.WasRestoredFromCache = true;
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            // 只隔离内容损坏的文件；被占用、无权限等 IO 失败下次可能恢复，不动原文件。
            AncillaryWork.Run("QUARANTINE_FAILED", () => File.Move(Path, Path + QuarantineSuffix, overwrite: true), Log);
            throw;
        }
    }

    internal static byte[] SerializeRoute(SolverResult result)
    {
        result.AssertCompleteTurnOutcomes();
        return JsonSerializer.SerializeToUtf8Bytes(result, Options(result.Forecast));
    }

    internal static SolverResult DeserializeRoute(ReadOnlySpan<byte> bytes, IntentForecast currentForecast)
    {
        SolverResult result = JsonSerializer.Deserialize<SolverResult>(bytes, Options(currentForecast))
            ?? throw new InvalidDataException("录像包中的预计算路线为空。");
        if (!result.TryValidateTurnOutcomes(out string? failure))
            throw new InvalidDataException($"录像路线回合统计不完整：{failure}。");
        return result;
    }

    // 写入或清理失败只损失这条缓存，已经算出的路线照常交付。
    public void StoreFirst(SolverResult result)
        => AncillaryWork.Run("STORE_FAILED", () => StoreFirstCore(result), Log);

    private void StoreFirstCore(SolverResult result)
    {
        if (result.WasRestoredFromCache
            || result.ResultScope == SolverResultScope.CurrentTurnAdoption
            || File.Exists(Path))
            return;
        string directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        byte[] bytes = SerializeRoute(result);
        string temporary = Path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, Path);
        }
        finally
        {
            AncillaryWork.Run("TEMP_CLEANUP_FAILED", () => File.Delete(temporary), Log);
        }
        DirectoryInfo info = new(directory);
        foreach (FileInfo obsolete in info.GetFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumEntries)
                     .Concat(info.GetFiles("*" + QuarantineSuffix)
                         .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumQuarantinedEntries)))
            AncillaryWork.Run("CLEANUP_FAILED", obsolete.Delete, Log);
    }

    private const string QuarantineSuffix = ".bad";
    private const int MaximumQuarantinedEntries = 8;

    private static void Log(string message)
        => Entry.Logger.Warn($"[CombatSolver/RouteCache] {message}");

    private static JsonSerializerOptions Options(IntentForecast forecast)
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(SolverResult))
                return;
            foreach (JsonPropertyInfo property in info.Properties)
            {
                PropertyInfo member = typeof(SolverResult).GetProperty(property.Name)!;
                if (member.GetSetMethod(nonPublic: true) is { } setter)
                    property.Set = (instance, value) => setter.Invoke(instance, [value]);
            }
        });
        JsonSerializerOptions options = new() { TypeInfoResolver = resolver };
        options.Converters.Add(new ForecastReferenceConverter(forecast));
        return options;
    }

    // Forecast contains live Creature/MoveState references. The exact root supplies a
    // newly captured forecast on reload; those objects never enter the cache file.
    private sealed class ForecastReferenceConverter(IntentForecast forecast) : JsonConverter<IntentForecast>
    {
        public override IntentForecast Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.True)
                throw new JsonException("Expected captured-root forecast reference.");
            return forecast;
        }

        public override void Write(Utf8JsonWriter writer, IntentForecast value, JsonSerializerOptions options)
            => writer.WriteBooleanValue(true);
    }
}

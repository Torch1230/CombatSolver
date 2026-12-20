using System.Text.Json.Serialization;
using CombatSolver.HotKernel;

namespace CombatSolver;

internal record struct RetainCardRandomnessRule(
    string CardId,
    bool PauseOnChoice,
    bool NeverPlay,
    bool RequireMinPlays = false)
{
    private int _minPlays = RetainCardRandomnessPolicy.MinimumMinPlays;

    public int MinPlays
    {
        get => Math.Clamp(_minPlays, RetainCardRandomnessPolicy.MinimumMinPlays, RetainCardRandomnessPolicy.MaximumMinPlays);
        init => _minPlays = value;
    }

    internal int RawMinPlays => _minPlays;

    public bool Equals(RetainCardRandomnessRule other)
        => string.Equals(CardId, other.CardId, StringComparison.Ordinal)
            && PauseOnChoice == other.PauseOnChoice
            && NeverPlay == other.NeverPlay
            && RequireMinPlays == other.RequireMinPlays
            && MinPlays == other.MinPlays;

    public override int GetHashCode()
        => HashCode.Combine(CardId, PauseOnChoice, NeverPlay, RequireMinPlays, MinPlays);

    public RetainCardRandomnessRule(
        string CardId,
        bool PauseOnChoice,
        bool NeverPlay,
        bool RequireMinPlays,
        int MinPlays)
        : this(CardId, PauseOnChoice, NeverPlay, RequireMinPlays)
    {
        this._minPlays = MinPlays;
    }

    [JsonIgnore]
    public bool IsActive => PauseOnChoice || NeverPlay || RequireMinPlays || MinPlays != RetainCardRandomnessPolicy.MinimumMinPlays;
}

/// <summary>
/// 「保留卡牌随机数」的固定牌表与规则归一化。随机印牌会推进战斗内的卡牌生成随机数，
/// 因此搜索可以按玩家配置跳过这些牌、要求至少打出若干次，或者在全自动打出后把选牌界面交还玩家。
/// </summary>
internal static class RetainCardRandomnessPolicy
{
    public const string DiscoveryCardId = "DISCOVERY";
    public const string AbundanceCardId = "ABUNDANCE";
    public const string SplashCardId = "SPLASH";
    public const int MinimumMinPlays = 1;
    public const int MaximumMinPlays = 999;

    public static readonly string[] SupportedCardIds =
    [
        DiscoveryCardId,
        AbundanceCardId,
        SplashCardId,
    ];

    public static HotCustomCardId ResolveHotCardId(string cardId) => cardId switch
    {
        DiscoveryCardId => HotCustomCardId.Discovery,
        AbundanceCardId => HotCustomCardId.Abundance,
        SplashCardId => HotCustomCardId.Splash,
        _ => HotCustomCardId.None,
    };

    public static int ResolveCardIndex(string cardId) => cardId switch
    {
        DiscoveryCardId => 0,
        AbundanceCardId => 1,
        SplashCardId => 2,
        _ => -1,
    };

    /// <summary>
    /// 去掉未启用、未知和重复的条目，并按固定牌表顺序排列；「打出时暂停」与「不打出该卡牌」
    /// 可以同时开启（用于在意外打出时暂停提醒玩家）。「至少打出 x 次」与「不打出该卡牌」互斥，
    /// 脏数据同时开启时以更强的「不打出该卡牌」为准。
    /// </summary>
    public static RetainCardRandomnessRule[] Normalize(
        IEnumerable<RetainCardRandomnessRule>? rules)
    {
        if (rules == null)
            return [];

        List<RetainCardRandomnessRule> normalized = [];
        foreach (string supported in SupportedCardIds)
        {
            bool found = false;
            bool pauseOnChoice = false;
            bool neverPlay = false;
            bool requireMinPlays = false;
            int minPlays = MinimumMinPlays;
            foreach (RetainCardRandomnessRule rule in rules)
            {
                if (!string.Equals(rule.CardId, supported, StringComparison.Ordinal))
                    continue;
                found = true;
                pauseOnChoice |= rule.PauseOnChoice;
                neverPlay |= rule.NeverPlay;
                requireMinPlays |= rule.RequireMinPlays;
                if (rule.MinPlays > minPlays)
                    minPlays = Math.Clamp(rule.MinPlays, MinimumMinPlays, MaximumMinPlays);
            }
            if (!found)
                continue;
            if (neverPlay)
                requireMinPlays = false;
            minPlays = Math.Clamp(minPlays, MinimumMinPlays, MaximumMinPlays);
            if (pauseOnChoice || neverPlay || requireMinPlays || minPlays != MinimumMinPlays)
                normalized.Add(new RetainCardRandomnessRule(
                    supported, pauseOnChoice, neverPlay, requireMinPlays, minPlays));
        }
        return [.. normalized];
    }

    /// <summary>
    /// 设置文件加载校验：拒绝未知牌、重复牌、非法次数，以及「至少打出」与「不打出」同时开启。
    /// </summary>
    public static RetainCardRandomnessRule[] ValidateAndCopy(
        IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        if (rules == null || rules.Count == 0)
            return [];

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (RetainCardRandomnessRule rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.CardId)
                || !SupportedCardIds.Contains(rule.CardId, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"未知的保留卡牌随机数卡牌 {rule.CardId}。");
            }
            if (!seen.Add(rule.CardId))
                throw new InvalidDataException($"重复的保留卡牌随机数卡牌 {rule.CardId}。");
            if ((rule.RequireMinPlays || rule.RawMinPlays > 0)
                && (rule.RawMinPlays < MinimumMinPlays || rule.RawMinPlays > MaximumMinPlays))
            {
                throw new InvalidDataException(
                    $"保留卡牌随机数卡牌 {rule.CardId} 的「至少打出次数」必须是 {MinimumMinPlays}..{MaximumMinPlays} 的整数。");
            }
            if (rule.NeverPlay && rule.RequireMinPlays)
            {
                throw new InvalidDataException(
                    $"保留卡牌随机数卡牌 {rule.CardId} 的「不打出该卡牌」和「至少打出」不能同时开启。");
            }
        }
        return Normalize(rules);
    }

    public static bool PauseOnChoice(
        IReadOnlyList<RetainCardRandomnessRule>? rules,
        string cardId)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (string.Equals(rule.CardId, cardId, StringComparison.Ordinal))
                return rule.PauseOnChoice;
        }
        return false;
    }

    public static bool NeverPlay(
        IReadOnlyList<RetainCardRandomnessRule>? rules,
        string cardId)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (string.Equals(rule.CardId, cardId, StringComparison.Ordinal))
                return rule.NeverPlay;
        }
        return false;
    }

    public static bool RequireMinPlays(
        IReadOnlyList<RetainCardRandomnessRule>? rules,
        string cardId)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (string.Equals(rule.CardId, cardId, StringComparison.Ordinal))
                return rule.RequireMinPlays;
        }
        return false;
    }

    public static int MinPlays(
        IReadOnlyList<RetainCardRandomnessRule>? rules,
        string cardId)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (string.Equals(rule.CardId, cardId, StringComparison.Ordinal))
                return Math.Clamp(rule.MinPlays, MinimumMinPlays, MaximumMinPlays);
        }
        return MinimumMinPlays;
    }

    public static bool HasNeverPlayRules(IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (rule.NeverPlay)
                return true;
        }
        return false;
    }

    public static bool HasMinPlaysRules(IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (rule.RequireMinPlays)
                return true;
        }
        return false;
    }

    public static bool NeverPlayRulesEqual(
        IReadOnlyList<RetainCardRandomnessRule>? before,
        IReadOnlyList<RetainCardRandomnessRule>? after)
    {
        foreach (string cardId in SupportedCardIds)
        {
            if (NeverPlay(before, cardId) != NeverPlay(after, cardId))
                return false;
        }
        return true;
    }

    public static bool MinPlaysRulesEqual(
        IReadOnlyList<RetainCardRandomnessRule>? before,
        IReadOnlyList<RetainCardRandomnessRule>? after)
    {
        foreach (string cardId in SupportedCardIds)
        {
            bool beforeRequired = RequireMinPlays(before, cardId);
            bool afterRequired = RequireMinPlays(after, cardId);
            if (beforeRequired != afterRequired)
                return false;
            if (beforeRequired && MinPlays(before, cardId) != MinPlays(after, cardId))
                return false;
        }
        return true;
    }

    public static string Describe(IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        List<string> parts = [];
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            List<string> flags = [];
            if (rule.PauseOnChoice)
                flags.Add("pause_on_choice");
            if (rule.NeverPlay)
                flags.Add("never_play");
            if (rule.RequireMinPlays)
                flags.Add($"min_plays={Math.Clamp(rule.MinPlays, MinimumMinPlays, MaximumMinPlays)}");
            if (flags.Count > 0)
                parts.Add($"{rule.CardId}={string.Join('+', flags)}");
        }
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }
}

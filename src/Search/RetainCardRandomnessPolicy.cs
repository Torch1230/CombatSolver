using System.Text.Json.Serialization;
using CombatSolver.HotKernel;

namespace CombatSolver;

internal readonly record struct RetainCardRandomnessRule(
    string CardId,
    bool PauseOnChoice,
    bool NeverPlay)
{
    [JsonIgnore]
    public bool IsActive => PauseOnChoice || NeverPlay;
}

/// <summary>
/// 「保留卡牌随机数」的固定牌表与规则归一化。随机印牌会推进战斗内的卡牌生成随机数，
/// 因此搜索可以按玩家配置跳过这些牌，或者在全自动打出后把选牌界面交还玩家。
/// </summary>
internal static class RetainCardRandomnessPolicy
{
    public const string DiscoveryCardId = "DISCOVERY";
    public const string AbundanceCardId = "ABUNDANCE";
    public const string SplashCardId = "SPLASH";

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

    /// <summary>
    /// 去掉未启用、未知和重复的条目，并按固定牌表顺序排列；同一张牌若两个选项同时开启，
    /// 以更强的「不打出该卡牌」为准，保证搜索不会因为脏设置而出现两套相反语义。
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
            foreach (RetainCardRandomnessRule rule in rules)
            {
                if (!string.Equals(rule.CardId, supported, StringComparison.Ordinal))
                    continue;
                found = true;
                pauseOnChoice |= rule.PauseOnChoice;
                neverPlay |= rule.NeverPlay;
            }
            if (!found)
                continue;
            if (neverPlay)
                pauseOnChoice = false;
            if (pauseOnChoice || neverPlay)
                normalized.Add(new RetainCardRandomnessRule(supported, pauseOnChoice, neverPlay));
        }
        return [.. normalized];
    }

    /// <summary>设置文件加载校验：拒绝未知牌、重复牌和两个互斥选项同时开启。</summary>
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
            if (rule.PauseOnChoice && rule.NeverPlay)
            {
                throw new InvalidDataException(
                    $"保留卡牌随机数卡牌 {rule.CardId} 的「选牌时暂停」和「不打出该卡牌」不能同时开启。");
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

    public static bool HasNeverPlayRules(IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (rule.NeverPlay)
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

    public static string Describe(IReadOnlyList<RetainCardRandomnessRule>? rules)
    {
        List<string> parts = [];
        foreach (RetainCardRandomnessRule rule in rules ?? [])
        {
            if (rule.NeverPlay)
                parts.Add($"{rule.CardId}=never_play");
            else if (rule.PauseOnChoice)
                parts.Add($"{rule.CardId}=pause_on_choice");
        }
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }
}

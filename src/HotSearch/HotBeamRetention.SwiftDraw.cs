using CombatSolver.HotKernel;

namespace CombatSolver.HotSearch;

internal sealed partial class HotBeamRetention
{
    // 从既有用药多样性名额中保留刚抽到可打牌的局面，以及它紧接着兑现收益的出牌。
    private static void SelectSwiftDrawContinuations(
        ReadOnlySpan<int> bucketNodes, HotNodeArena arena, ushort swiftSlots, int quota,
        ReadOnlySpan<ulong> nodeSigs, Span<ulong> sigKeys, Span<byte> sigCounts, int sigMask,
        byte maxClonesPerSig, Span<byte> marks, Span<int> dst, ref int selectedCount)
    {
        for (int picked = 0; picked < quota; picked++)
        {
            int best = -1;
            int bestPriority = -1;
            int bestValue = -1;
            bool preferDraw = picked % 2 == 0;
            for (int i = 0; i < bucketNodes.Length; i++)
            {
                if (marks[i] != 0)
                    continue;

                ref readonly HotSearchNode node = ref arena.GetRef(bucketNodes[i]);
                if (node.ParentId < 0 || (node.PotionMask & swiftSlots) == 0)
                    continue;

                ref readonly HotSearchNode parent = ref arena.GetRef(node.ParentId);
                bool draw = HasFreshSwiftDraw(in node, in parent, swiftSlots);
                int payoff = draw || parent.ParentId < 0 ? 0
                    : SwiftDrawPayoff(in node, in parent, in arena.GetRef(parent.ParentId), swiftSlots);
                if ((!draw && payoff == 0) || GetSigCount(nodeSigs[i], sigKeys, sigCounts, sigMask) >= maxClonesPerSig)
                    continue;

                int priority = draw == preferDraw ? 1 : 0;
                int value = draw ? node.PlayableHandCount * 7 + Math.Min((int)node.Energy, 6) : payoff;
                if (priority > bestPriority || (priority == bestPriority && value > bestValue))
                {
                    best = i;
                    bestPriority = priority;
                    bestValue = value;
                }
            }

            if (best < 0)
                break;
            TryConsumeSig(nodeSigs[best], sigKeys, sigCounts, sigMask, maxClonesPerSig);
            marks[best] = 1;
            dst[selectedCount++] = bucketNodes[best];
        }
    }

    internal static bool HasFreshSwiftDraw(in HotSearchNode node, in HotSearchNode parent, ushort swiftSlots)
        => node.Action.Kind == HotActionKind.UsePotion
            && node.Turn == parent.Turn
            && ((node.PotionMask & ~parent.PotionMask) & swiftSlots) != 0
            && node.PlayableHandCount > parent.PlayableHandCount;

    internal static int SwiftDrawPayoff(
        in HotSearchNode node, in HotSearchNode parent, in HotSearchNode beforeDraw, ushort swiftSlots)
    {
        if (node.Action.Kind != HotActionKind.PlayCard || node.Turn != parent.Turn
            || !HasFreshSwiftDraw(in parent, in beforeDraw, swiftSlots))
            return 0;

        return Math.Max(0, (parent.EnemyHp - node.EnemyHp)
            + Math.Max(0, node.EffectiveDefense - parent.EffectiveDefense)
            - (node.HpLost - parent.HpLost));
    }
}

using System.Text.Json;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;

namespace OfflineSearchHarness;

internal static class SwiftDrawRetentionChecks
{
    public static int Run()
    {
        const ushort swiftSlot = 2;
        HotSearchNode before = new() { Turn = 4, PlayableHandCount = 2 };
        HotSearchNode drawn = before;
        drawn.Action = new HotAction(HotActionKind.UsePotion, 1, -1);
        drawn.PotionMask = swiftSlot;
        drawn.PlayableHandCount = 4;
        drawn.EnemyHp = 30;
        Check(HotBeamRetention.HasFreshSwiftDraw(in drawn, in before, swiftSlot), "应保留刚抽到可打牌的路线");

        HotSearchNode noNewPlay = drawn;
        noNewPlay.PlayableHandCount = before.PlayableHandCount;
        Check(!HotBeamRetention.HasFreshSwiftDraw(in noNewPlay, in before, swiftSlot), "没有新增可打牌时不保留");
        Check(!HotBeamRetention.HasFreshSwiftDraw(in drawn, in before, 1), "其他药水槽位不参与");
        Check(!HotBeamRetention.HasFreshSwiftDraw(in drawn, in before, 0), "没有自选付费迅捷药水时不参与");
        HotSearchNode alreadyUsed = before;
        alreadyUsed.PotionMask = swiftSlot;
        Check(!HotBeamRetention.HasFreshSwiftDraw(in drawn, in alreadyUsed, swiftSlot), "旧用药标记不算新抽牌");

        HotSearchNode played = drawn;
        played.Action = new HotAction(HotActionKind.PlayCard, 0, 0);
        played.EnemyHp = 20;
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in before, swiftSlot) == 10, "第一张牌兑现伤害");
        played.EnemyHp = drawn.EnemyHp;
        played.EffectiveDefense = 5;
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in before, swiftSlot) == 5, "第一张牌兑现格挡");
        played.HpLost = 5;
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in before, swiftSlot) == 0, "自伤抵消收益");
        played.HpLost = 0;
        played.Turn++;
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in before, swiftSlot) == 0, "不延续到下一回合");
        played.Turn = drawn.Turn;
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in alreadyUsed, swiftSlot) == 0, "旧药水不继续占名额");
        played.Action = new HotAction(HotActionKind.UsePotion, 0, 0);
        Check(HotBeamRetention.SwiftDrawPayoff(in played, in drawn, in before, swiftSlot) == 0, "连续喝药不算出牌收益");
        Console.WriteLine("PASS: 迅捷药水保留规则 11 项检查通过");
        return 0;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    // 在离线宿主里用游戏自己的动作队列打完测试路线，核对实际剩余药水和胜负。
    public static void ReplayFirstTurn(CombatState combat, MainLoopContext loop, SolverResult result, string outputDirectory)
    {
        var player = LocalContext.GetMe(combat) ?? throw new InvalidOperationException("缺少本地玩家");
        var spent = new List<string>();
        int hpLost = 0;
        foreach (PlanAction action in result.BestNode.Actions)
        {
            Check(action.Kind is PlanActionKind.PlayCard or PlanActionKind.UsePotion,
                "这组测试的路线应在第一回合结束前获胜");
            Check(!action.GetActionChoicesInExecutionOrder().Any(), "测试路线不应需要交互选牌");
            var target = combat.GetCreature(action.TargetCombatId);
            int hpBefore = player.Creature.CurrentHp;
            if (action.Kind == PlanActionKind.UsePotion)
            {
                var potion = player.GetPotionAtSlotIndex(action.PotionSlot)
                    ?? throw new InvalidOperationException("计划中的药水槽为空");
                Check(potion.Id.Entry == action.PotionId, "药水身份和计划不一致");
                RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.UsePotion(potion, target));
                Check(player.GetPotionAtSlotIndex(action.PotionSlot) == null, "药水未被消耗");
                spent.Add(potion.Id.Entry);
            }
            else
            {
                var card = SolverController.FindCardForDeployment(player.PlayerCombatState!.Hand.Cards, action);
                RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(card, target));
            }
            hpLost += Math.Max(0, hpBefore - player.Creature.CurrentHp);
        }

        bool won = RealCombatDriver.GetLiveOutcome(combat) == HotCombatOutcome.Victory;
        Check(won && hpLost == 0, "游戏动作回放应零战损获胜");
        File.WriteAllText(Path.Combine(outputDirectory, "swift-deployment.json"), JsonSerializer.Serialize(new
        {
            won,
            hpLost,
            potions = spent,
        }));
    }
}

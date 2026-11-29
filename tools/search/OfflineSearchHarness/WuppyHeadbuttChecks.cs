using CombatSolver.HotKernel;

namespace OfflineSearchHarness;

internal static class WuppyHeadbuttChecks
{
    public static int Run(MainLoopContext loop)
    {
        try
        {
            var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                EncounterId = "BOWLBUGS_NORMAL",
                Seed = "WUPPYHEADBUTT",
                Relics = ["WUPPY"],
            });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            var machine = root.Rules.GetMonsterMachine(root.RootState.Enemies[0].MonsterDefId)
                ?? throw new InvalidOperationException("缺少盛碗虫（石）的行动表");

            (string Label, int WuppyHp, int Block, int PlayerHpLoss, int RemainingBlock, string NextMove)[] cases =
            [
                ("完整代挡，有格挡", root.RootState.Wuppy.CurrentHp, 4, 0, 4, "STUNNED"),
                ("完整代挡，零格挡", root.RootState.Wuppy.CurrentHp, 0, 0, 0, "HEADBUTT_MOVE"),
                ("剩余伤害被格挡吸收", 12, 4, 0, 1, "STUNNED"),
                ("剩余伤害穿过格挡", 10, 4, 1, 0, "HEADBUTT_MOVE"),
            ];

            int failures = 0;
            foreach (var test in cases)
            {
                CombatHotState state = root.RootState;
                HotColdSidecar? cold = root.RootCold;
                state.Player.Block = test.Block;
                state.Wuppy.CurrentHp = test.WuppyHp;
                HotMonsters.ExecuteMonsterMove(ref state, ref cold, root.Rules, new HotExecScratch(), enemySlot: 0);

                int hpLoss = root.RootState.Player.CurrentHp - state.Player.CurrentHp;
                string nextMove = machine.Nodes[state.Enemies[0].CurrentMoveNode].MoveId;
                bool passed = state.Wuppy.CurrentHp < test.WuppyHp
                    && hpLoss == test.PlayerHpLoss
                    && state.Player.Block == test.RemainingBlock
                    && nextMove == test.NextMove;
                Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] 盛碗虫（石）头槌（{test.Label}）: "
                    + $"玩家失去 {hpLoss} HP，剩余格挡 {state.Player.Block}，下次行动 {nextMove}");
                if (!passed)
                    failures++;
            }

            return failures;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }
}

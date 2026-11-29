using CombatSolver.HotKernel;

namespace OfflineSearchHarness;

internal static class ThornsDamageSettlementChecks
{
    public static int Run(MainLoopContext loop)
    {
        try
        {
            var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                EncounterId = "BOWLBUGS_NORMAL",
                Seed = "THORNSSETTLEMENT",
                PlayerHp = 80,
                PlayerMaxHp = 80,
                InitialPowers = [new("THORNS_POWER", 3), new("EXPLOSIVE_POWER", 7, OnPlayer: false, EnemyIndex: 0)],
            });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            (string Label, int EnemyHp, int Block, int Damage, int PlayerHp)[] cases =
            [
                ("荆棘引爆，两个伤害各自计算格挡", 3, 2, 6, 69),
                ("荆棘引爆，无格挡", 3, 0, 8, 65),
                ("荆棘未击杀，只有原攻击", 4, 2, 6, 74),
            ];

            int failures = 0;
            foreach (var test in cases)
            {
                CombatHotState state = root.RootState;
                HotColdSidecar? cold = root.RootCold;
                state.Player.Block = test.Block;
                state.Enemies[0].Vital.CurrentHp = test.EnemyHp;
                int damage = HotCombatEngine.DealDamage(ref state, ref cold, root.Rules,
                    new HotExecScratch(), dealerSlot: 3, targetSlot: 0, baseDamage: 8, isPoweredAttack: true);

                bool passed = damage == test.Damage && state.Player.CurrentHp == test.PlayerHp
                    && state.Player.Block == 0 && state.Enemies[0].Vital.CurrentHp == test.EnemyHp - 3;
                Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {test.Label}: "
                    + $"原攻击伤害 {damage}，玩家剩余 {state.Player.CurrentHp} HP");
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

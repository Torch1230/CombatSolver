using CombatSolver.HotKernel;

namespace OfflineSearchHarness;

internal static class DecimillipedeTerminalChecks
{
    public static int Run(MainLoopContext loop)
    {
        try
        {
            var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                EncounterId = "DECIMILLIPEDE_ELITE",
                Seed = "DECIMILLIPEDETERMINAL",
            });
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState state = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            HotExecScratch scratch = new();

            HotCombatEngine.KillCreature(ref state, ref cold, root.Rules, scratch, 3, force: false);
            bool heldForRevive = state.Enemies[0].DeathPhase == HotDeathPhase.Reviving
                && state.TerminalOutcome == HotCombatOutcome.Ongoing;
            Console.WriteLine($"[{(heldForRevive ? "PASS" : "FAIL")}] 残杀千足虫还有存活节段时，倒下的节段可继续复活");

            // 对应回放中的暂时存活标志。节段生命仍为零，最后一节死亡时应将其清除。
            state.Enemies[0].Vital.Flags |= HotCreatureFlags.Alive;
            HotCombatEngine.KillCreature(ref state, ref cold, root.Rules, scratch, 4, force: false);
            HotCombatEngine.KillCreature(ref state, ref cold, root.Rules, scratch, 5, force: false);

            bool allDead = state.TerminalOutcome == HotCombatOutcome.Victory;
            for (int i = 0; i < state.EnemyCount; i++)
            {
                ref readonly HotEnemy enemy = ref state.Enemies[i];
                allDead &= enemy.Vital.CurrentHp == 0 && enemy.DeathPhase == HotDeathPhase.PermanentlyDead
                    && (enemy.Vital.Flags & HotCreatureFlags.Alive) == 0;
            }
            Console.WriteLine($"[{(allDead ? "PASS" : "FAIL")}] 残杀千足虫全部节段永久死亡，结算结果 {state.TerminalOutcome}");
            return (heldForRevive ? 0 : 1) + (allDead ? 0 : 1);
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }
}

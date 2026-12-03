using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using STS2RitsuLib.Patching.Models;

namespace CombatSolver;

internal sealed class CombatPreEndSnapshotPatch : IPatchMethod
{
    private static readonly Type TurnStateType = typeof(CombatManager).Assembly.GetType(
        "MegaCrit.Sts2.Core.Combat.CombatTurnState", throwOnError: true)!;
    private static readonly System.Reflection.PropertyInfo TurnCombat = AccessTools.Property(TurnStateType, "State");

    public static string PatchId => "combat_solver_pre_end_snapshot";
    public static string Description => "采集战斗胜利结算前的状态";
    public static ModPatchTarget[] GetTargets() => [new(typeof(CombatManager), "EndCombatInternal", [TurnStateType])];

    [HarmonyPriority(Priority.First)]
    public static void Prefix(CombatManager __instance, object __0)
    {
        if (__instance.IsInProgress && TurnCombat.GetValue(__0) is CombatState combat
            && ReferenceEquals(combat, __instance.DebugOnlyGetState()))
            SolverController.CaptureWorldlinePreEnd(combat);
    }
}

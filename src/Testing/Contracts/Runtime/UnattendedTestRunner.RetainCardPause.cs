using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertRetainCardPauseResumeAsync(CombatState combat, Player player)
    {
        SolverSettingsData previousSettings = SolverSettings.Current;
        try
        {
            foreach (CardModel card in player.PlayerCombatState!.Hand.Cards.ToArray())
                await MegaCrit.Sts2.Core.Commands.CardCmd.Discard(new MegaCrit.Sts2.Core.GameActions.Multiplayer.BlockingPlayerChoiceContext(), card);
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            if (combat.Enemies.Count > 0)
            {
                await MegaCrit.Sts2.Core.Commands.CreatureCmd.SetCurrentHp(combat.Enemies[0], Math.Min(30, combat.Enemies[0].MaxHp));
            }
            foreach (UnattendedCardInjection injection in new[]
                     {
                         new UnattendedCardInjection { CardId = "DISCOVERY", Pile = "Hand" },
                         new UnattendedCardInjection { CardId = "STRIKE_IRONCLAD", Pile = "Hand" },
                     })
            {
                await InjectCardAsync(combat, player, injection);
            }
            SetEnergy(player, 3);
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();

            SolverSettings.ApplyForTesting(previousSettings with
            {
                RetainCardRandomnessRules =
                [
                    new RetainCardRandomnessRule(
                        RetainCardRandomnessPolicy.DiscoveryCardId,
                        PauseOnChoice: true,
                        NeverPlay: false),
                ],
                DeploymentFastMode = SolverDeploymentFastMode.Instant,
                DeploymentInterActionDelaySeconds = 0,
            });
            SolverController.BeginCombat(combat);
            _protocolHost.EnableAutomaticTurnSearch();
            SolverController.SetFullAuto(_host, combat, enabled: true);

            DateTime pauseDeadline = DateTime.UtcNow.AddSeconds(20);
            while (!SolverController.HasRetainCardPauseResume)
            {
                EnsureWithinDeadline();
                if (DateTime.UtcNow >= pauseDeadline)
                    throw new TimeoutException("Retain card pause did not occur within 20 seconds.");
                await NextFrameAsync();
            }
            PlanCardChoice planned = SolverController.PendingRetainCardPausePlannedChoiceForTesting
                ?? throw new InvalidOperationException("Missing retain-card pause plan.");
            PlanCardToken token = planned.Cards.Single();

            NChooseACardSelectionScreen? screen = null;
            DateTime screenDeadline = DateTime.UtcNow.AddSeconds(10);
            while (screen == null)
            {
                EnsureWithinDeadline();
                if (DateTime.UtcNow >= screenDeadline)
                    throw new TimeoutException("Choose-card screen did not appear.");
                screen = FindChooseScreen(_host);
                if (screen == null)
                    await NextFrameAsync();
            }
            // Let the native open-gate and tween settle before emitting a real holder press.
            for (int i = 0; i < 30; i++)
                await NextFrameAsync();
            NGridCardHolder holder = Descendants<NGridCardHolder>(screen)
                .FirstOrDefault(candidate => candidate.CardModel != null
                    && string.Equals(candidate.CardModel.Id.Entry, token.CardId, StringComparison.Ordinal)
                    && candidate.CardModel.CurrentUpgradeLevel == token.UpgradeLevel)
                ?? throw new InvalidOperationException($"Choose-card screen has no planned option {token.CardId}+{token.UpgradeLevel}.");
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);

            DateTime captureDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!SolverController.RetainCardPauseSelectionCapturedForTesting)
            {
                EnsureWithinDeadline();
                if (DateTime.UtcNow >= captureDeadline)
                    throw new TimeoutException("Manual planned selection was not captured.");
                await NextFrameAsync();
            }

            int actionsBeforeResume = SolverController.SolverActionCountForTesting;
            int enemyHpBeforeResume = combat.Enemies.Sum(static enemy => enemy.CurrentHp);
            int turnBeforeResume = player.PlayerCombatState!.TurnNumber;
            // Click full auto as soon as the selection is captured; the native card action may still be
            // resolving, which exercises the post-action-completion resume path as well.
            SolverController.SetFullAuto(_host, combat, enabled: true);

            DateTime resumeDeadline = DateTime.UtcNow.AddSeconds(10);
            bool progressed = false;
            while (!progressed)
            {
                EnsureWithinDeadline();
                progressed = SolverController.SolverActionCountForTesting > actionsBeforeResume
                    || combat.Enemies.Sum(static enemy => enemy.CurrentHp) < enemyHpBeforeResume
                    || (player.PlayerCombatState?.TurnNumber ?? turnBeforeResume) > turnBeforeResume
                    || !CombatManager.Instance.IsInProgress;
                if (progressed)
                    break;
                if (DateTime.UtcNow >= resumeDeadline)
                {
                    throw new TimeoutException(
                        $"Retain-card resume stalled: full_auto={SolverController.FullAutoEnabled} " +
                        $"searching={SolverController.IsSearching} deploying={SolverController.IsDeploying} " +
                        $"has_pause={SolverController.HasRetainCardPauseResume} " +
                        $"captured={SolverController.RetainCardPauseSelectionCapturedForTesting}.");
                }
                await NextFrameAsync();
            }
            _completedChecks.Add("RetainCardPauseResume:ManualPlannedSelectionThenFullAutoProgressed");
        }
        finally
        {
            SolverSettings.ApplyForTesting(previousSettings);
        }
    }

    private static NChooseACardSelectionScreen? FindChooseScreen(Node root)
    {
        if (root is NChooseACardSelectionScreen choose && GodotObject.IsInstanceValid(choose) && choose.IsInsideTree())
            return choose;
        foreach (Node child in root.GetChildren())
        {
            if (FindChooseScreen(child) is { } found)
                return found;
        }
        return null;
    }

    private static IEnumerable<T> Descendants<T>(Node node) where T : Node
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is T match)
                yield return match;
            foreach (T descendant in Descendants<T>(child))
                yield return descendant;
        }
    }
}

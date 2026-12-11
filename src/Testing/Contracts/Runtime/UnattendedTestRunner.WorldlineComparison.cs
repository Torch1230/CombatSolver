using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using CombatSolver.HotKernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertWorldlineComparisonAsync(CombatState combat, Player player)
    {
        NGame host = NGame.Instance!;
        SolverSettingsData saved = SolverSettings.Current;
        bool automaticTurnSearch = _protocolHost.AutomaticTurnSearchEnabled;
        _protocolHost.SetAutomaticTurnSearchEnabledForTesting(false);
        try
        {
            SolverSettings.ApplyForTesting(saved with
            {
                SolverDisabled = false,
                AutomaticCalculationEnabled = false,
                AutoEnableFullAuto = false,
                StopAtAcceptableBattleHpLoss = false,
                PerformancePreset = SolverPerformancePreset.High,
            });

            Creature primary = combat.Enemies.First(enemy => enemy.IsAlive && enemy.IsPrimaryEnemy);
            Creature? secondary = combat.Enemies.FirstOrDefault(enemy => enemy.IsAlive && enemy != primary);
            if (secondary != null && secondary.IsPrimaryEnemy)
                await PowerCmd.Apply<MinionPower>(new BlockingPlayerChoiceContext(), secondary, 1, null, null);
            await CreatureCmd.SetCurrentHp(primary, 1);
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            SolverController.RequestSearch(host, combat, SearchReason.Manual);
            SolverResult solver = await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
            string anchorId = SolverController.WorldlineAnchorCheckpointIdForTesting
                ?? throw new InvalidOperationException($"Worldline fixture failed to anchor: {solver.StopReason}.");

            if (_request.ScenarioId == "WORLDLINE-DEPLOYMENT-DRIFT")
            {
                SolverController.RequestSearch(host, combat, SearchReason.DeploymentDrift);
                await WaitForManualSearchResultAsync(host, TimeSpan.FromSeconds(25));
                if (SolverController.ManualDivergenceCountForTesting != 0
                    || CombatBugReportExporter.CurrentWorldline != null)
                    throw new InvalidOperationException("Deployment drift was credited to a player.");
                _completedChecks.Add("Worldline:DeploymentDriftWithoutPlayerInput");
                return;
            }

            if (_request.ScenarioId == "WORLDLINE-FLEE")
            {
                await CreatureCmd.Escape(primary);
                await CombatManager.Instance.CheckWinCondition();
                if (CombatBugReportExporter.SelectedWorldline != null)
                    throw new InvalidOperationException("Escape produced a worldline witness.");
                _completedChecks.Add("Worldline:EscapeHasNoWitness");
                return;
            }

            if (secondary == null || secondary.IsPrimaryEnemy)
                throw new InvalidOperationException("The worldline contract requires an encounter with two living enemies.");
            HotRootBundle root = CombatRootSnapshot.CaptureHotRoot(combat).HotRoot;
            CombatHotState primaryDefeated = root.RootState;
            for (int i = 0; i < primaryDefeated.EnemyCount; i++)
            {
                if (primaryDefeated.Enemies[i].Vital.CombatId != primary.CombatId)
                    continue;
                primaryDefeated.Enemies[i].Vital.Flags &= ~HotCreatureFlags.Alive;
                primaryDefeated.Enemies[i].Vital.CurrentHp = 0;
            }
            if (!HotCombatEngine.HasAnyLivingEnemy(in primaryDefeated)
                || !HotCombatEngine.CheckWinCondition(ref primaryDefeated, root.Rules)
                || primaryDefeated.TerminalOutcome != HotCombatOutcome.Victory)
                throw new InvalidOperationException("A surviving secondary enemy vetoed a kernel victory.");

            CardModel defend = player.PlayerCombatState!.Hand.Cards.First(card => card.Id.Entry == "DEFEND_IRONCLAD");
            CombatReplayRecording recording = CombatReplayRecording.Pending!;
            long playerSequence = recording.EventCursor;
            if (!await PlayNativeCardAsync(defend, null))
                throw new InvalidOperationException("Could not play the worldline fixture's Defend.");
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();

            // Exercise persistence independently of whether this fixture improves on the real solver.
            string candidateId = CombatBugReportExporter.RecordCheckpoint(combat, "worldline_contract_projection",
                null, string.Empty)!;
            int turn = player.PlayerCombatState.TurnNumber;
            WorldlineValue anchor = new(true, 0, 0, false, -1000, 0, 10, 0, turn)
            {
                PlayerHp = 70,
                PlayerMaxHp = 80,
            };
            WorldlineValue candidate = anchor with
            {
                NetPersistentHpDeltaCenti = -700, ProjectedBattleHpLost = 7, PlayerHp = 73,
            };
            CombatBugReportExporter.ConfirmWorldline(anchorId, candidateId, playerSequence,
                WorldlineWitnessKind.ReSearch, turn, turn, anchor, candidate);
            if (CombatBugReportExporter.CurrentWorldline?.CandidateCheckpointId != candidateId)
                throw new InvalidOperationException("The checkpoint writer did not confirm both fixture endpoints.");
            for (int i = 0; i < 9; i++)
            {
                CombatBugReportExporter.RecordCheckpoint(combat, "worldline_contract_retention", null, string.Empty);
                await CombatBugReportExporter.DrainCheckpointWritesForTesting();
            }

            CardModel attack = player.PlayerCombatState.Hand.Cards.First(card =>
                card.Type == CardType.Attack && card.CanPlayTargeting(primary));
            if (!await PlayNativeCardAsync(attack, primary))
                throw new InvalidOperationException("Could not play the worldline fixture's lethal attack.");
            while (CombatManager.Instance.IsInProgress || CombatBugReportExporter.CurrentWorldline != null)
            {
                EnsureWithinDeadline();
                await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            string path = await CombatBugReportExporter.ExportCurrentAsync(Path.GetTempPath());
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(path);
                using JsonDocument report = JsonDocument.Parse(zip.GetEntry("report.json")!.Open());
                using JsonDocument index = JsonDocument.Parse(zip.GetEntry("replay/checkpoint.json")!.Open());
                JsonElement witness = report.RootElement.GetProperty("worldlineComparison");
                JsonElement[] checkpoints = index.RootElement.GetProperty("checkpoints").EnumerateArray().ToArray();
                if (index.RootElement.GetProperty("sessionId").GetString() != report.RootElement.GetProperty("combat").GetProperty("sessionId").GetString()
                    || witness.GetProperty("comparisonVersion").GetInt32() != 2
                    || witness.GetProperty("trigger").GetString() != "ManualResearch"
                    || witness.GetProperty("verdict").GetString() != "Improved"
                    || witness.GetProperty("anchorCheckpointId").GetString() != anchorId
                    || witness.GetProperty("currentCheckpointId").GetString() != candidateId
                    || witness.GetProperty("deltas").GetProperty("netEconomicValueCenti").GetInt64() != 300
                    || witness.GetProperty("anchor").GetProperty("netEconomicValueCenti").GetInt64() != -1000
                    || witness.GetProperty("candidate").GetProperty("netEconomicValueCenti").GetInt64() != -700
                    || checkpoints.Length > 6 || !checkpoints.Any(item => item.GetProperty("checkpointId").GetString() == anchorId)
                    || !checkpoints.Any(item => item.GetProperty("checkpointId").GetString() == candidateId))
                    throw new InvalidOperationException("The recent combat export lost its pinned checkpoint pair.");

                JsonElement hpLoss = report.RootElement.GetProperty("hpLoss");
                JsonElement projection = report.RootElement.GetProperty("manualProjectionComparison");
                int reduction = hpLoss.GetProperty("before").GetInt32() - hpLoss.GetProperty("after").GetInt32();
                int additional = Math.Max(0, projection.GetProperty("currentProjectedBattlePotionCount").GetInt32()
                    - projection.GetProperty("previousProjectedBattlePotionCount").GetInt32());
                if (hpLoss.GetProperty("reduction").GetInt32() != reduction
                    || hpLoss.GetProperty("additionalPotionCount").GetInt32() != additional
                    || hpLoss.GetProperty("potionHpCost").GetInt32() != 9 * additional
                    || hpLoss.GetProperty("potionAdjustedHpReduction").GetInt32() != reduction - 9 * additional)
                    throw new InvalidOperationException("The retained projection lost its schema-2 arithmetic.");

                JsonElement preEnd = checkpoints.Single(item => item.GetProperty("label").GetString() == "worldline_pre_end");
                using JsonDocument preEndState = JsonDocument.Parse(zip.GetEntry(preEnd.GetProperty("replayStatePath").GetString()!)!.Open());
                if (preEndState.RootElement.GetProperty("history").GetArrayLength() == 0)
                    throw new InvalidOperationException("The lethal-turn snapshot did not retain native combat history.");

                WorldlineWitness actual = CombatBugReportExporter.SelectedWorldline! with
                {
                    Kind = WorldlineWitnessKind.CombatVictory,
                    CandidateCheckpointId = preEnd.GetProperty("checkpointId").GetString()!,
                };
                using JsonDocument actualReport = JsonDocument.Parse(CombatBugReportMetadata.Serialize(
                    Guid.NewGuid().ToString("N"), null,
                    CombatBugReportMetadata.CaptureCombat(combat, actual.SessionId, null),
                    SolverController.CaptureBugReportClassificationForExport(), actual));
                JsonElement actualWire = actualReport.RootElement.GetProperty("worldlineComparison");
                if (actualWire.GetProperty("trigger").GetString() != "ActualVictory"
                    || actualWire.GetProperty("currentCheckpointId").GetString() != actual.CandidateCheckpointId
                    || actualWire.GetProperty("currentEngine").ValueKind != JsonValueKind.Null
                    || !actualWire.GetProperty("candidate").GetProperty("won").GetBoolean()
                    || actualReport.RootElement.GetProperty("hpLoss").ValueKind != JsonValueKind.Null
                    || actualReport.RootElement.GetProperty("manualProjectionComparison").ValueKind != JsonValueKind.Null
                    || actualReport.RootElement.GetProperty("comparisonKind").ValueKind != JsonValueKind.Null)
                    throw new InvalidOperationException("The actual victory report did not use the extension-only schema.");
            }
            finally { File.Delete(path); }
            _completedChecks.Add("Worldline:SecondaryEnemy:LethalTurnCapture:DualCheckpointRetention:RecentExport");
        }
        finally
        {
            SolverSettings.ApplyForTesting(saved);
            _protocolHost.SetAutomaticTurnSearchEnabledForTesting(automaticTurnSearch);
        }
    }

    private static async Task<SolverResult> WaitForManualSearchResultAsync(NGame host, TimeSpan timeout)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (SolverController.LastSearchFailureForTesting is { } failure)
                throw new InvalidOperationException($"战斗内搜索失败：{failure}");
            if (!SolverController.IsSearching)
            {
                if (SolverController.LastCompletedResultForTesting is { } result)
                    return result;
                throw new InvalidOperationException("战斗内搜索提前结束但未产生结果。");
            }
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        throw new TimeoutException($"等待战斗内搜索完成超时（{timeout.TotalSeconds:0.#} 秒）。");
    }
}

using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed record WorldlineAnchor(
    CombatRootSnapshot Root, SearchPolicySnapshot Policy, SolverSettingsSnapshot Settings,
    HotRouteKey Terminal, WorldlineValue Value, string CheckpointId, IReadOnlyList<PlanAction> Actions,
    IReadOnlyList<PlanCardChoice> SetupChoices, PotionModel?[] Bottles, SolverPotionDirective[] Directives);

internal sealed class WorldlineAnchorTracker(CombatBugReportUploadPolicy uploadPolicy) : IDisposable
{
    private sealed record PendingAction(GameAction? Native, HotAction Action, string Origin, long Sequence,
        int EscapesBefore,
        List<WorldlineChoice> Choices);
    private sealed record EndSample(HotRootBundle Root, PotionModel?[] Bottles, string? CheckpointId, bool Escape);

    private readonly Dictionary<GameAction, (INetAction Action, string Origin, long Sequence)> _queued = [];
    private WorldlineAnchor? _anchor;
    private CombatState? _combat;
    private CombatReplayRecording? _recording;
    private ActionExecutor? _executor;
    private WorldlineReplay? _prefix;
    private PendingAction? _pending;
    private EndSample? _end;
    private int _followedActions;
    private long? _divergence;
    private bool _invalid;
    public bool HasSettledPlayerDivergence => !_invalid && _divergence.HasValue;
    public string? AnchorCheckpointId => _anchor?.CheckpointId;
    public bool CanCaptureSetupRoot(CombatState combat) => _anchor == null && !_invalid && Eligible(combat);

    public void ObserveSearchRoot(CombatState combat, CapturedHotRoot live)
    {
        if (_prefix != null && ReferenceEquals(combat, _combat))
            Settle(live.HotRoot, _anchor!.Root.PlayerIdentity.PotionSlots, victory: false);
    }

    public void ObserveSearch(CombatState combat, WorldlineSearchInput input, SolverResult result, string? checkpointId)
    {
        var (root, _, policy, settings, bottles, _) = input;
        if (_invalid)
        {
            LogSkip("observe", "already_invalid", $"turn={root.StartTurnNumber}");
            return;
        }
        if (checkpointId == null)
        {
            LogSkip("observe", "missing_checkpoint", $"turn={root.StartTurnNumber}");
            return;
        }
        if (!TryCheckEligible(combat, out string? ineligibleReason))
        {
            LogSkip("observe", ineligibleReason!, $"turn={root.StartTurnNumber}");
            return;
        }
        if (result.ExactTerminalRouteKey is not { } rawTerminal)
        {
            LogSkip("observe", "no_exact_terminal",
                $"turn={root.StartTurnNumber} scope={result.ResultScope} stop={result.StopReason} boundary={result.BoundaryReason}");
            return;
        }
        if (!rawTerminal.HasCentiPrecision)
        {
            LogSkip("observe", "missing_centi_precision",
                $"turn={root.StartTurnNumber} won={rawTerminal.Won} scope={result.ResultScope}");
            return;
        }

        HotRouteKey terminal = rawTerminal;
        bool defeatTerminalEligible = !terminal.Won && !terminal.Survives && !terminal.IsEventDefeat
            && (result.IsDefeatProven || result.OnlyDeathRoutesFound);
        bool defeatSearchCompleted = result.StopReason is not (SearchStopReason.None or SearchStopReason.PlayerTarget
            or SearchStopReason.ActionLimit or SearchStopReason.CapacityLimit);
        if (!WorldlineComparison.TryQualifySearch(
                isSearchCompletion: result.ResultScope == SolverResultScope.SearchCompletion,
                isRouteAdoption: result.ResultScope == SolverResultScope.RouteAdoption,
                isPreliminary: result.IsPreliminary,
                stopped: false,
                hasExactCentiTerminal: terminal.HasCentiPrecision,
                terminalWon: terminal.Won,
                defeatTerminalEligible: defeatTerminalEligible,
                defeatSearchCompleted: defeatSearchCompleted,
                out string? qualifySkipReason))
        {
            LogSkip("observe", qualifySkipReason!,
                $"turn={root.StartTurnNumber} won={terminal.Won} scope={result.ResultScope} " +
                $"stop={result.StopReason} boundary={result.BoundaryReason} " +
                $"defeat_proven={result.IsDefeatProven} only_death={result.OnlyDeathRoutesFound}");
            return;
        }

        WorldlineValue value = ReadTerminal(in terminal);
        if (_anchor is { } anchor)
        {
            bool samePolicy = MatchesPolicy(anchor, settings, policy.TheftPolicy);
            if (!samePolicy)
            {
                LogSkip("observe", "policy_changed", $"turn={root.StartTurnNumber}");
                return;
            }
            bool sameRoot = _followedActions == 0 && root.LiveStamp == anchor.Root.LiveStamp
                && policy.RelicTargets.SequenceEqual(anchor.Policy.RelicTargets)
                && policy.GrowthOpportunityTargets.RequiredRewards == anchor.Policy.GrowthOpportunityTargets.RequiredRewards
                && policy.GrowthOpportunityTargets.UnboundedSources.SequenceEqual(
                    anchor.Policy.GrowthOpportunityTargets.UnboundedSources);
            if (!WorldlineComparison.CanTighten(sameRoot, samePolicy, HasSettledPlayerDivergence,
                WorldlineComparison.Compare(anchor.Value, value, _prefix!.PreservesResources)))
            {
                if (!HasSettledPlayerDivergence)
                {
                    LogSkip("observe", sameRoot ? "anchor_not_tightened" : "no_player_divergence",
                        $"turn={root.StartTurnNumber} followed={_followedActions}");
                    return;
                }
                if (!terminal.Won)
                {
                    LogSkip("observe", "candidate_not_won", $"turn={root.StartTurnNumber}");
                    return;
                }
                if (_pending != null)
                {
                    LogSkip("observe", "pending_action_unsettled", $"turn={root.StartTurnNumber}");
                    return;
                }
                if (!_prefix!.Matches(root.HotRoot, anchor.Bottles, root.PlayerIdentity.PotionSlots, victory: false))
                {
                    Invalidate("suffix_root_mismatch");
                    return;
                }
                VerifySuffix(result, terminal, checkpointId, anchor);
                return;
            }
        }

        WorldlineReplay origin = new(input);
        if (!origin.AllowsAnchor(in terminal))
        {
            LogSkip("anchor", "hard_potion_constraint_unsatisfied",
                $"turn={root.StartTurnNumber} checkpoint={checkpointId} won={terminal.Won}");
            return;
        }
        if (!CombatBugReportExporter.PinWorldlineAnchor(checkpointId))
        {
            LogSkip("anchor", "pin_checkpoint_failed",
                $"turn={root.StartTurnNumber} checkpoint={checkpointId}");
            return;
        }
        bool tightened = _anchor != null;
        SolverPotionDirective[] directives = bottles.Select((potion, slot) => potion == null
            ? SolverPotionDirective.Smart
            : policy.PotionStrategy.Directives.FirstOrDefault(entry =>
                entry.Slot == slot && entry.PotionId == potion.Id.Entry).Directive).ToArray();
        _anchor = new(root, policy, settings, terminal,
            value with { PostCombatRelicHeal = origin.AnchorRelicHeal(in terminal) },
            checkpointId, result.BestNode.Actions.ToArray(), result.TurnSetupChoices.ToArray(), bottles, directives);
        _prefix = origin;
        Entry.Logger.Info(
            $"[CombatSolver/Worldline] {(tightened ? "anchor_tightened" : "anchor_set")} " +
            $"checkpoint={checkpointId} turn={root.StartTurnNumber} won={terminal.Won} " +
            $"hp_loss={terminal.ProjectedBattleHpLost} potions={terminal.ProjectedBattlePotionCount} " +
            $"scope={result.ResultScope} cached={result.WasRestoredFromCache} " +
            $"stop={result.StopReason} boundary={result.BoundaryReason} action_truncs={result.ActionLimitTruncations}");
        if (policy.IncludeTurnSetup)
            _pending = new(null, HotAction.TurnSetup(), "system", 0, CountPrimaryEscapes(combat), []);
        if (_executor != null)
            return;
        _combat = combat;
        _recording = CombatReplayRecording.Pending;
        _executor = RunManager.Instance.ActionExecutor;
        _executor.BeforeActionExecuted += BeforeAction;
        _executor.AfterActionExecuted += AfterAction;
    }

    public void RecordAction(CombatReplayRecording recording, GameAction action, INetAction netAction,
        string origin, long sequence)
    {
        if (!_invalid && ReferenceEquals(recording, _recording) && origin != "system")
            _queued.Add(action, (netAction, origin, sequence));
    }

    public void RecordChoice(CombatReplayRecording recording, NetPlayerChoiceResult result,
        RecordedChoiceContext? context, string origin, long sequence, uint? duringActionId)
    {
        if (_invalid || !ReferenceEquals(recording, _recording))
            return;
        if (_pending == null || context == null
            || (duringActionId.HasValue && _pending.Action.Kind is HotActionKind.PlayCard or HotActionKind.UsePotion
                && _pending.Native?.Id != duringActionId)
            || !TryReadChoice(result, context, out var cards))
        {
            Invalidate("missing_choice_binding");
            return;
        }
        _pending.Choices.Add(new WorldlineChoice(cards, Origin: origin, Sequence: sequence));
    }

    private void BeforeAction(GameAction action)
    {
        if (_invalid || action is GenericHookGameAction or ReadyToBeginEnemyTurnAction)
            return;
        if (ReferenceEquals(_pending?.Native, action))
            return;
        if (_combat is not { } combat || !Eligible(combat)
            || !_queued.Remove(action, out var recorded)
            || !TryCapture(combat, out var live)
            || !Settle(live, _anchor!.Root.PlayerIdentity.PotionSlots, victory: false)
            || !_prefix!.TryBind(_anchor!.Root.PlayerIdentity, recorded.Action, out HotAction bound))
        {
            Invalidate("missing_action_binding");
            return;
        }
        _pending = new(action, bound, recorded.Origin, recorded.Sequence, CountPrimaryEscapes(combat), []);
    }

    private void AfterAction(GameAction action)
    {
        if (_invalid || _pending is not { Action.Kind: not HotActionKind.EndTurn } pending
            || !ReferenceEquals(pending.Native, action)
            || CombatManager.Instance.IsOverOrEnding
            || CombatManager.Instance.EndingPlayerTurnPhaseOne || CombatManager.Instance.EndingPlayerTurnPhaseTwo)
            return;
        if (TryCapture(_combat!, out var live))
            Settle(live, _anchor!.Root.PlayerIdentity.PotionSlots, victory: false);
    }

    private bool Settle(HotRootBundle live, IReadOnlyList<PotionModel?> liveBottles, bool victory)
    {
        if (_invalid || _anchor is not { } anchor)
            return false;
        if (_recording?.IncompleteReason != null)
            return Invalidate("incomplete_recording");
        WorldlineReplay replay = _prefix!;
        PendingAction? pending = _pending;
        PlanAction? expected = _followedActions < anchor.Actions.Count ? anchor.Actions[_followedActions] : null;
        HotAction expectedAction = default;
        if (pending != null && pending.Native?.State != GameActionState.Canceled)
        {
            bool setup = pending.Action.Kind == HotActionKind.TurnSetup;
            if (setup)
                expectedAction = HotAction.TurnSetup();
            else if (_divergence == null && (expected == null || !replay.TryBind(expected, out expectedAction)))
                return Invalidate("missing_expected_action");
            WorldlineChoice[]? expectedChoices = _divergence == null && pending.Action == expectedAction
                ? setup ? ToWorldlineChoices(anchor.SetupChoices) : ExpectedChoices(expected!)
                : null;
            WorldlineReplay? expectedReplay = expectedChoices == null
                || (expectedChoices.Length == 0 && pending.Choices.Count == 0) ? null : replay.Fork();
            if (!TryStep(replay, pending.Action, pending.Choices))
                return Invalidate("action_replay");
            if (_divergence == null)
            {
                if (pending.Action != expectedAction)
                {
                    if (pending.Origin != "player")
                        return Invalidate("unattributed_action_divergence");
                    _divergence = pending.Sequence;
                }
                else if (expectedReplay != null)
                {
                    if (!TryStep(expectedReplay, expectedAction, expectedChoices!))
                        return Invalidate("expected_choice_binding");
                    if (!replay.LastSelections.SequenceEqual(expectedReplay.LastSelections))
                    {
                        if (!MatchChoices(expectedChoices!, pending.Choices, out long? playerChoice)
                            || playerChoice == null)
                            return Invalidate("unattributed_choice_divergence");
                        _divergence = playerChoice;
                    }
                }
                if (!setup)
                    _followedActions++;
            }
        }
        if (!replay.Matches(live, anchor.Bottles, liveBottles, victory))
            return Invalidate("live_state_mismatch");
        _pending = null;
        return true;
    }

    public void CapturePreEnd(CombatState combat)
    {
        if (_invalid || _end != null || !ReferenceEquals(_combat, combat)
            || _anchor == null || !Eligible(combat) || !TryCapture(combat, out var root))
            return;
        CombatHotState hot = root.RootState;
        string? checkpointId = CombatBugReportExporter.RecordCheckpoint(
            combat, "worldline_pre_end", SolverController.CurrentResultForBugReport,
            SolverController.ReplanAuditForBugReport,
            ContinuationStamp.CaptureFromHot(in hot, root.RootCold, root.Rules).StateText);
        _end = new(root, _anchor.Root.PlayerIdentity.PotionSlots.ToArray(), checkpointId,
            CountPrimaryEscapes(combat) > (_pending?.EscapesBefore ?? 0));
    }

    public void ConfirmVictory(CombatState combat)
    {
        if (_invalid)
        {
            LogSkip("confirm_victory", "already_invalid");
            return;
        }
        if (_anchor is not { } anchor)
        {
            LogSkip("confirm_victory", "no_anchor");
            return;
        }
        if (!ReferenceEquals(combat, _combat))
        {
            LogSkip("confirm_victory", "combat_mismatch");
            return;
        }
        if (_end is not { } sample)
        {
            LogSkip("confirm_victory", "missing_pre_end_snapshot");
            return;
        }
        if (sample.Escape)
        {
            LogSkip("confirm_victory", "primary_escaped");
            return;
        }
        if (sample.CheckpointId is not { } checkpoint)
        {
            LogSkip("confirm_victory", "missing_pre_end_checkpoint");
            return;
        }
        if (!TryCheckEligible(combat, out string? ineligibleReason))
        {
            LogSkip("confirm_victory", ineligibleReason!);
            return;
        }
        if (!MatchesPolicy(anchor, SolverSettings.Capture(), SolverController.ResolveTheftPolicy(combat)))
        {
            LogSkip("confirm_victory", "policy_changed");
            return;
        }
        if (!Settle(sample.Root, sample.Bottles, victory: true))
        {
            LogSkip("confirm_victory", "settle_failed");
            return;
        }
        if (!HasSettledPlayerDivergence)
        {
            LogSkip("confirm_victory", "no_player_divergence");
            return;
        }
        if (!WorldlineComparison.IsVictoryWitness(nativeVictory: true, _prefix!.IsVictory, _prefix.PlayerHp > 0))
        {
            LogSkip("confirm_victory", "victory_witness_mismatch",
                $"sim_victory={_prefix.IsVictory} sim_hp={_prefix.PlayerHp}");
            return;
        }
        if (!_prefix.TryValue(out var candidate))
        {
            LogSkip("confirm_victory", "candidate_policy_unsatisfied");
            return;
        }
        Publish(anchor, candidate, checkpoint, WorldlineWitnessKind.CombatVictory, candidate.Turn);
    }

    private static int CountPrimaryEscapes(CombatState combat)
        => combat.EscapedCreatures.Count(creature => creature.IsPlayer || creature.IsPrimaryEnemy);

    private void VerifySuffix(SolverResult result, HotRouteKey terminal, string checkpointId, WorldlineAnchor anchor)
    {
        WorldlineReplay candidate = _prefix!.Fork();
        foreach (PlanAction action in result.BestNode.Actions)
        {
            if (!candidate.TryBind(action, out HotAction bound))
            {
                LogSkip("verify_suffix", "action_bind_failed", $"turn={action.Turn} kind={action.Kind}");
                return;
            }
            if (!TryStep(candidate, bound, ExpectedChoices(action)))
            {
                LogSkip("verify_suffix", "action_step_failed", $"turn={action.Turn} kind={action.Kind}");
                return;
            }
        }
        if (candidate.PlayerHp != terminal.PlayerHp || candidate.PlayerMaxHp != terminal.EndPlayerMaxHp)
        {
            LogSkip("verify_suffix", "terminal_hp_mismatch",
                $"replay_hp={candidate.PlayerHp}/{candidate.PlayerMaxHp} terminal_hp={terminal.PlayerHp}/{terminal.EndPlayerMaxHp}");
            return;
        }
        if (!candidate.TryValue(out var value))
        {
            LogSkip("verify_suffix", "candidate_policy_unsatisfied", $"turn={result.StartTurnNumber}");
            return;
        }
        if (value.Turn != terminal.CombatEndedTurn)
        {
            LogSkip("verify_suffix", "terminal_turn_mismatch",
                $"replay_turn={value.Turn} terminal_turn={terminal.CombatEndedTurn}");
            return;
        }
        Publish(anchor, value, checkpointId, WorldlineWitnessKind.ReSearch, result.StartTurnNumber);
    }

    private void Publish(WorldlineAnchor anchor, WorldlineValue candidate, string candidateId,
        WorldlineWitnessKind kind, int candidateRootTurn)
    {
        WorldlineVerdict verdict = WorldlineComparison.Compare(anchor.Value, candidate, _prefix!.PreservesResources);
        if (verdict is not (WorldlineVerdict.Improved or WorldlineVerdict.RescueVictory))
        {
            LogSkip("publish", $"verdict_{verdict}",
                $"kind={kind} anchor_hp_loss={anchor.Value.ProjectedBattleHpLost} " +
                $"candidate_hp_loss={candidate.ProjectedBattleHpLost} " +
                $"net_delta_centi={candidate.NetValueCenti - anchor.Value.NetValueCenti}");
            return;
        }
        if (_divergence is not long sequence)
        {
            LogSkip("publish", "missing_divergence_sequence", $"kind={kind} verdict={verdict}");
            return;
        }
        WorldlineValue? previousCandidate = CombatBugReportExporter.CurrentWorldline?.Candidate;
        if (!WorldlineComparison.ShouldConfirmCandidate(
                verdict,
                kind,
                previousCandidate,
                candidate,
                _prefix.PreservesResources))
        {
            LogSkip("publish", "not_better_than_previous",
                $"kind={kind} verdict={verdict} candidate_hp_loss={candidate.ProjectedBattleHpLost}");
            return;
        }
        if (verdict == WorldlineVerdict.RescueVictory)
            Entry.Logger.Info($"[CombatSolver/Worldline] verdict=RescueVictory kind={kind} hp_loss={candidate.ProjectedBattleHpLost}");
        if (CombatBugReportExporter.ConfirmWorldline(anchor.CheckpointId, candidateId, sequence, kind,
                anchor.Root.StartTurnNumber, candidateRootTurn, anchor.Value, candidate))
        {
            Entry.Logger.Info(
                $"[CombatSolver/Worldline] confirmed kind={kind} verdict={verdict} " +
                $"anchor={anchor.CheckpointId} candidate={candidateId} " +
                $"hp_loss={anchor.Value.ProjectedBattleHpLost}->{candidate.ProjectedBattleHpLost} " +
                $"potions={anchor.Value.ProjectedBattlePotionCount}->{candidate.ProjectedBattlePotionCount} " +
                $"net_delta_centi={candidate.NetValueCenti - anchor.Value.NetValueCenti}");
        }
    }

    private bool Eligible(CombatState state)
        => TryCheckEligible(state, out _);

    private bool TryCheckEligible(CombatState state, out string? reason)
    {
        uploadPolicy.Observe(state);
        if (state.Players.Count != 1 || RunManager.Instance.NetService.Type != NetGameType.Singleplayer)
        {
            reason = "not_singleplayer";
            return false;
        }
        if (!uploadPolicy.AllowsPlayerUploadGuidance)
        {
            reason = "upload_policy_disallowed";
            return false;
        }
        if (!CombatBugReportExporter.HasCleanWorldlineRecording)
        {
            reason = "unclean_recording";
            return false;
        }
        reason = null;
        return true;
    }

    private static void LogSkip(string stage, string reason, string? detail = null)
        => Entry.Logger.Info(string.IsNullOrEmpty(detail)
            ? $"[CombatSolver/Worldline] skip stage={stage} reason={reason}"
            : $"[CombatSolver/Worldline] skip stage={stage} reason={reason} {detail}");

    private bool TryCapture(CombatState combat, out HotRootBundle root)
    {
        try
        {
            root = HotRootBuilder.BuildFromLive(combat);
            return true;
        }
        catch (NotSupportedException)
        {
            root = default!;
            return Invalidate("unsupported_live_state");
        }
    }

    private static bool TryStep(WorldlineReplay replay, HotAction action, IReadOnlyList<WorldlineChoice> choices)
    {
        try
        {
            return replay.TryStep(action, choices);
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (SearchTransitionException)
        {
            return false;
        }
    }

    public bool Invalidate(string reason)
    {
        if (!_invalid && _anchor != null)
            Entry.Logger.Info($"[CombatSolver/Worldline] evidence_stopped={reason}");
        _invalid = true;
        _queued.Clear();
        _pending = null;
        return false;
    }

    public void Dispose()
    {
        if (_executor != null)
        {
            _executor.BeforeActionExecuted -= BeforeAction;
            _executor.AfterActionExecuted -= AfterAction;
        }
    }

    private static bool MatchesPolicy(WorldlineAnchor anchor, SolverSettingsSnapshot current, SolverTheftPolicy? theft)
    {
        SolverSettingsSnapshot before = anchor.Settings;
        return theft == anchor.Policy.TheftPolicy
            && before.PotionPolicy == current.PotionPolicy && before.PotionThresholds == current.PotionThresholds
            && before.ActTransitionBossHpStrategy == current.ActTransitionBossHpStrategy
            && before.FinalBossHpStrategy == current.FinalBossHpStrategy
            && before.AcceptableBattleHpLoss == current.AcceptableBattleHpLoss
            && before.StopAtAcceptableBattleHpLoss == current.StopAtAcceptableBattleHpLoss
            && before.GrowthBudgets.Equals(current.GrowthBudgets)
            && before.IgnoreLongTermRewards == current.IgnoreLongTermRewards
            && before.PredictPotionReward == current.PredictPotionReward
            && before.BrightestFlameMaxHpLossLimit == current.BrightestFlameMaxHpLossLimit
            && before.RetainCardRandomnessRules.SequenceEqual(current.RetainCardRandomnessRules)
            && before.RelicStrategyEnabled == current.RelicStrategyEnabled
            && before.RelicCounterRules.SequenceEqual(current.RelicCounterRules)
            && anchor.Bottles.Select((bottle, slot) => bottle == null
                || anchor.Directives[slot] == SolverSettings.ResolvePotionDirective(slot, bottle.Id.Entry)).All(equal => equal);
    }

    private static WorldlineValue ReadTerminal(in HotRouteKey key)
        => new(key.Won, key.DeathSaveUseCount, key.OutstandingStolen, key.ForfeitsGold,
            key.NetPersistentHpDeltaCenti, key.NetPotionOpportunityCostCenti, key.ProjectedBattleHpLost,
            key.ProjectedBattlePotionCount, key.CombatEndedTurn)
        {
            PlayerHp = key.PlayerHp,
            PlayerMaxHp = key.EndPlayerMaxHp,
            GrowthHpCredit = key.GrowthHpCredit,
            RelicHpCredit = key.RelicHpCredit,
            RelicHealingHpCredit = key.RelicHealingHpCredit,
            OriginalPotionsUsedMask = key.PotionMask,
            ExplicitPotionUses = key.ExplicitPotionCount,
        };

    private static WorldlineChoice[] ExpectedChoices(PlanAction action)
        => ToWorldlineChoices(action.GetActionChoicesInExecutionOrder().Concat(action.TurnStartChoices ?? []));

    private static WorldlineChoice[] ToWorldlineChoices(IEnumerable<PlanCardChoice> choices)
        => choices.Select(choice => new WorldlineChoice(choice.Cards, choice.SourcePile)).ToArray();

    private static bool MatchChoices(WorldlineChoice[] expected, List<WorldlineChoice> actual, out long? playerChoice)
    {
        playerChoice = null;
        if (expected.Length != actual.Count)
            return false;
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i].Cards.Select(ChoiceIdentity).SequenceEqual(actual[i].Cards.Select(ChoiceIdentity)))
                continue;
            if (actual[i].Origin != "player")
                return false;
            playerChoice = actual[i].Sequence;
            return true;
        }
        return true;
    }

    private static (string, int, string) ChoiceIdentity(PlanCardToken card)
        => (card.CardId, card.UpgradeLevel, card.StateKey);

    private static bool TryReadChoice(NetPlayerChoiceResult result, RecordedChoiceContext context,
        out IReadOnlyList<PlanCardToken> cards)
    {
        cards = [];
        int[]? picks = result.type switch
        {
            PlayerChoiceType.Index => result.indexes?.ToArray(),
            PlayerChoiceType.CombatCard => result.combatCards?.Select(card =>
                Array.FindIndex(context.Options, item => item.NativeId == card.CombatCardIndex)).ToArray(),
            PlayerChoiceType.CanonicalCard => result.canonicalCards?.Select(card =>
                Array.FindIndex(context.Options, item => item.ModelId == card.Id.ToString())).ToArray(),
            _ => null,
        };
        if (picks == null || picks.Any(index => (uint)index >= context.Options.Length))
            return false;
        cards = picks.Select(index =>
        {
            RecordedCardIdentity card = context.Options[index];
            string id = card.ModelId[(card.ModelId.LastIndexOf('.') + 1)..];
            int occurrence = context.Options.Take(index).Count(option => option.State == card.State);
            return new PlanCardToken(id, card.Upgrade, card.State, -1, occurrence, id);
        }).ToArray();
        return true;
    }
}

namespace CombatSolver;

internal readonly record struct WorldlineBannerView(
    bool ShowAnomalyBanner,
    bool ShowInCombatWorldlineBanner,
    bool ShowPostCombatWorldlineBar,
    WorldlineWitness? ActiveWorldline);

internal sealed class WorldlineBannerState
{
    private string? _submittedSessionId;
    private string? _dismissedPostCombatKey;
    private WorldlineWitness? _postCombatWitness;

    public WorldlineWitness? PostCombatWitness => _postCombatWitness;

    public static string WitnessKey(WorldlineWitness witness)
        => $"{witness.SessionId}:{witness.Kind}:{witness.CandidateCheckpointId}";

    public bool IsSubmitted(WorldlineWitness? witness)
        => witness != null
            && string.Equals(_submittedSessionId, witness.SessionId, StringComparison.Ordinal);

    public bool TryEnterPostCombat(WorldlineWitness? selectedWorldline, bool combatWon)
    {
        if (selectedWorldline == null
            || (!combatWon && selectedWorldline.Kind != WorldlineWitnessKind.CombatVictory)
            || IsSubmitted(selectedWorldline)
            || string.Equals(_dismissedPostCombatKey, WitnessKey(selectedWorldline), StringComparison.Ordinal))
        {
            _postCombatWitness = null;
            return false;
        }
        _postCombatWitness = selectedWorldline;
        return true;
    }

    public void DismissPostCombat()
    {
        if (_postCombatWitness is { } witness)
            _dismissedPostCombatKey = WitnessKey(witness);
        _postCombatWitness = null;
    }

    public void ClearPostCombat()
    {
        _postCombatWitness = null;
    }

    public void OnCombatStarting()
    {
        _postCombatWitness = null;
        _dismissedPostCombatKey = null;
    }

    public void MarkSubmitted(WorldlineWitness? selectedWorldline)
    {
        if (selectedWorldline != null)
            _submittedSessionId = selectedWorldline.SessionId;
    }

    public WorldlineBannerView Evaluate(
        bool inCombat,
        bool hasAnomalyPrompt,
        WorldlineWitness? currentWorldline,
        WorldlineWitness? selectedWorldline)
    {
        if (inCombat)
        {
            return new WorldlineBannerView(
                ShowAnomalyBanner: hasAnomalyPrompt,
                ShowInCombatWorldlineBanner: currentWorldline != null,
                ShowPostCombatWorldlineBar: false,
                ActiveWorldline: currentWorldline);
        }

        WorldlineWitness? postCombat = _postCombatWitness != null
            && selectedWorldline != null
            && string.Equals(_postCombatWitness.SessionId, selectedWorldline.SessionId, StringComparison.Ordinal)
                ? selectedWorldline
                : null;
        return new WorldlineBannerView(
            ShowAnomalyBanner: false,
            ShowInCombatWorldlineBanner: false,
            ShowPostCombatWorldlineBar: postCombat != null,
            ActiveWorldline: postCombat);
    }
}

internal static class WorldlineBannerText
{
    public static string Describe(WorldlineWitness witness)
    {
        WorldlineValue anchor = witness.Anchor;
        WorldlineValue candidate = witness.Candidate;
        bool isActualVictory = witness.Kind == WorldlineWitnessKind.CombatVictory;
        int anchorHpLoss = anchor.ProjectedBattleHpLost;
        int candidateHpLoss = candidate.ProjectedBattleHpLost;
        int anchorPotions = anchor.ProjectedBattlePotionCount;
        int candidatePotions = candidate.ProjectedBattlePotionCount;

        if (witness.IsRescueVictory)
        {
            if (isActualVictory)
            {
                return candidatePotions > 0
                    ? SolverText.Format($"你逆转了求解器判负的对局！实际掉血 {candidateHpLoss} HP · 用 {candidatePotions} 药，欢迎一键提交！")
                    : SolverText.Format($"你逆转了求解器判负的对局！实际掉血 {candidateHpLoss} HP · 0 药，欢迎一键提交！");
            }
            return candidatePotions > 0
                ? SolverText.Format($"你逆转了求解器判负的对局！预计掉血 {candidateHpLoss} HP · 用 {candidatePotions} 药，欢迎一键提交！")
                : SolverText.Format($"你逆转了求解器判负的对局！预计掉血 {candidateHpLoss} HP · 0 药，欢迎一键提交！");
        }

        int hpSaved = anchorHpLoss - candidateHpLoss;
        int potionDelta = candidatePotions - anchorPotions;

        if (hpSaved > 0)
        {
            if (potionDelta == 0)
            {
                return isActualVictory
                    ? SolverText.Format($"你打出了更优世界线：掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP）")
                    : SolverText.Format($"你打出了更优世界线：预计掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP）");
            }
            if (potionDelta < 0)
            {
                int potionsSaved = -potionDelta;
                return isActualVictory
                    ? SolverText.Format($"你打出了更优世界线：掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP，省 {potionsSaved} 药）")
                    : SolverText.Format($"你打出了更优世界线：预计掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP，省 {potionsSaved} 药）");
            }
            return isActualVictory
                ? SolverText.Format($"你打出了更优世界线：掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP，多用 {potionDelta} 药）")
                : SolverText.Format($"你打出了更优世界线：预计掉血 {anchorHpLoss} → {candidateHpLoss}（少掉 {hpSaved} HP，多用 {potionDelta} 药）");
        }

        if (potionDelta < 0)
        {
            int potionsSaved = -potionDelta;
            if (hpSaved == 0)
            {
                return isActualVictory
                    ? SolverText.Format($"你打出了更优世界线：用药 {anchorPotions} → {candidatePotions}（省 {potionsSaved} 药，掉血同为 {candidateHpLoss} HP）")
                    : SolverText.Format($"你打出了更优世界线：预计用药 {anchorPotions} → {candidatePotions}（省 {potionsSaved} 药，掉血同为 {candidateHpLoss} HP）");
            }
            return isActualVictory
                ? SolverText.Format($"你打出了更优世界线：用药 {anchorPotions} → {candidatePotions}（省 {potionsSaved} 药，掉血 {anchorHpLoss} → {candidateHpLoss} HP）")
                : SolverText.Format($"你打出了更优世界线：预计用药 {anchorPotions} → {candidatePotions}（省 {potionsSaved} 药，掉血 {anchorHpLoss} → {candidateHpLoss} HP）");
        }

        if (candidate.DeathSaveUseCount < anchor.DeathSaveUseCount)
        {
            return isActualVictory
                ? SolverText.Format($"你打出了更优世界线：省下保命触发（掉血 {anchorHpLoss} → {candidateHpLoss} HP）")
                : SolverText.Format($"你打出了更优世界线：预计省下保命触发（掉血 {anchorHpLoss} → {candidateHpLoss} HP）");
        }

        long netDeltaCenti = candidate.NetValueCenti - anchor.NetValueCenti;
        if (netDeltaCenti > 0)
        {
            double netHpGain = netDeltaCenti / 100d;
            return isActualVictory
                ? SolverText.Format($"你打出了更优世界线：综合收益 +{netHpGain:0.#} 等价 HP（掉血 {anchorHpLoss} → {candidateHpLoss} HP）")
                : SolverText.Format($"你打出了更优世界线：预计综合收益 +{netHpGain:0.#} 等价 HP（掉血 {anchorHpLoss} → {candidateHpLoss} HP）");
        }

        return isActualVictory
            ? SolverText.Get("你打出了比求解器更优的世界线！欢迎一键提交，帮求解器继续进化！")
            : SolverText.Get("你打出了比求解器更优的世界线！（手操路线预计更优，欢迎一键提交）");
    }
}

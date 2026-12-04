namespace CombatSolver;

/// <summary>
/// Maps <see cref="SearchPhaseKind"/> and optional focus turn to localized player-facing phase text.
/// </summary>
internal static class SearchPhaseText
{
    public static string SourceTemplate(SearchPhaseKind phaseKind, int phaseFocusTurn = 0)
        => phaseKind switch
        {
            SearchPhaseKind.BaselineNoPotion => "正在推演无药路线",
            SearchPhaseKind.BaselineRoute => "正在推演基础路线",
            SearchPhaseKind.EvaluatingPotions => "正在评估用药方案",
            SearchPhaseKind.OptimizingPotions => "正在尝试节省药水",
            SearchPhaseKind.SeekingSurvival => "正在寻找获胜路线",
            SearchPhaseKind.DeepeningStrategy => "正在深化多套打法",
            SearchPhaseKind.ExploringAltOpenings => "正在尝试不同开局",
            SearchPhaseKind.RefiningEndgame when phaseFocusTurn > 0 => "正在优化第 {0} 回合后打法",
            SearchPhaseKind.RefiningEndgame => "正在精修局部走法",
            SearchPhaseKind.WideDeepening => "正在扩大范围深度推演",
            _ => "后台计算中",
        };

    public static string Format(SearchPhaseKind phaseKind, int phaseFocusTurn = 0)
        => phaseKind switch
        {
            SearchPhaseKind.BaselineNoPotion => SolverText.Get("正在推演无药路线"),
            SearchPhaseKind.BaselineRoute => SolverText.Get("正在推演基础路线"),
            SearchPhaseKind.EvaluatingPotions => SolverText.Get("正在评估用药方案"),
            SearchPhaseKind.OptimizingPotions => SolverText.Get("正在尝试节省药水"),
            SearchPhaseKind.SeekingSurvival => SolverText.Get("正在寻找获胜路线"),
            SearchPhaseKind.DeepeningStrategy => SolverText.Get("正在深化多套打法"),
            SearchPhaseKind.ExploringAltOpenings => SolverText.Get("正在尝试不同开局"),
            SearchPhaseKind.RefiningEndgame when phaseFocusTurn > 0 => SolverText.Format($"正在优化第 {phaseFocusTurn} 回合后打法"),
            SearchPhaseKind.RefiningEndgame => SolverText.Get("正在精修局部走法"),
            SearchPhaseKind.WideDeepening => SolverText.Get("正在扩大范围深度推演"),
            _ => SolverText.Get("后台计算中"),
        };
}

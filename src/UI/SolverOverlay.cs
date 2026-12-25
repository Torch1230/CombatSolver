using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes;

namespace CombatSolver;

internal enum SolverOverlayPresentation
{
    Ready,
    Deploying,
    ExecutedHistory,
    Searching,
}

internal static class SolverOverlay
{
    private enum ResizeEdge
    {
        Right,
        Bottom,
        BottomRight,
    }

    private const string LayerName = "CombatSolverOverlay";
    private const long ResizeLayoutIntervalMilliseconds = 16;
    private const double ActiveSearchProgressMaximum = 0.95d;
    private const double MaxElapsedClockLeadSeconds = 1d;
    private const string SpeedXWarningText =
        "检测到皮皮极速（SpeedX）：其悬浮显示可能持续产生大量临时内存，触发频繁回收，加重长时间游玩时的卡顿。\n需要战斗加速时，建议使用求解器自带的“瞬间”：设置 > 常规 > 自动执行，将“自动出牌速度”设为“瞬间”，“牌间额外停顿（秒）”设为 0。玩家和怪物回合均加速，局外保持原速。点击本消息后不再提示";
    private static Color Background => SolverUiTokens.Palette.Background;
    private static Color Surface => SolverUiTokens.Palette.Surface;
    private static Color Border => SolverUiTokens.Palette.Border;
    private static Color Accent => SolverUiTokens.Palette.Accent;
    private static Color TextPrimary => SolverUiTokens.Palette.TextPrimary;
    private static Color TextMuted => SolverUiTokens.Palette.TextMuted;
    private static Color Warning => SolverUiTokens.Palette.Warning;
    private static Color Danger => SolverUiTokens.Palette.Danger;
    private static Color Success => SolverUiTokens.Palette.Success;

    private static CanvasLayer? _layer;
    private static SolverOverlayInputBridge? _inputBridge;
    private static PanelContainer? _panel;
    private static Viewport? _viewport;
    private static ScrollContainer? _routeScroll;
    private static VBoxContainer? _routesContainer;
    private static VBoxContainer? _primaryColumn;
    private static VBoxContainer? _body;
    private static VBoxContainer? _mainStack;
    private static ColorRect? _footerDivider;
    private static SolverSettingsPanel? _settingsPanel;
    private static Label? _rewardOutcomeLabel;
    private static Label? _usedPotionOutcomeLabel;
    private static PanelContainer? _summaryStatusBadge;
    private static Label? _summaryStateLabel;
    private static Label? _searchHeadlineLabel;
    private static HBoxContainer? _statisticsRow;
    private static RichTextLabel? _searchDetailText;
    private static Label? _summaryContextLabel;
    private static PanelContainer? _summaryPanel;
    private static RichTextLabel? _summaryText;
    private static Label? _progressText;
    private static Label? _reviewText;
    private static MarginContainer? _detailsSlot;
    private static ProgressBar? _searchProgressBar;
    private static HFlowContainer? _routeHeadingRow;
    private static PanelContainer? _routeOutcomePanel;
    private static Label? _routeHeadingLabel;
    private static readonly SolverRouteRow[] RouteRows = new SolverRouteRow[SolverWeights.UiTurnRows];
    private static PanelContainer? _detailsPanel;
    private static Label? _deathOutcomeLabel;
    private static Label? _potionOutcomeLabel;
    private static Label? _hpOutcomeLabel;
    private static Label? _hpRecoveredOutcomeLabel;
    private static RichTextLabel? _detailsText;
    private static SolverDetailsButton? _detailsButton;
    private static Button? _recalculateButton;
    private static Button? _stopSearchButton;
    private static Button? _adoptRouteButton;
    private static Button? _freezeRouteButton;
    private static Button? _executeButton;
    private static Button? _fullAutoButton;
    private static SolverActionBar? _actionBar;
    private static Button? _solverEnabledButton;
    private static Label? _stolenResourceOutcomeLabel;
    private static HFlowContainer? _strategyOutcomeRow;
    private static CheckButton? _autoEnableFullAutoSwitch;
    private static Button? _collapseButton;
    private static Button? _settingsButton;
    private static Button? _potionStrategyButton;
    private static Button? _growthStrategyButton;
    private static SolverGrowthStrategyPanel? _growthStrategyPanel;
    private static bool _growthStrategyVisible;
    private static Button? _relicStrategyButton;
    private static SolverRelicStrategyPanel? _relicStrategyPanel;
    private static bool _relicStrategyVisible;
    private static Button? _bossHpStrategyHintButton;
    private static Button? _speedXWarningButton;
    private static SolverPotionStrategyPanel? _potionStrategyPanel;
    private static Control? _rightResizeHandle;
    private static Control? _bottomResizeHandle;
    private static Control? _cornerResizeHandle;
    private enum FeedbackUploadOutcome
    {
        None,
        Succeeded,
        Failed,
    }

    private static PanelContainer? _feedbackBanner;
    private static Label? _feedbackBannerLabel;
    private static Button? _feedbackUploadButton;
    private static SolverButtonStyle? _renderedFeedbackUploadButtonStyle;
    private static PanelContainer? _worldlineBanner;
    private static Label? _worldlineBannerLabel;
    private static Button? _worldlineUploadButton;
    private static SolverButtonStyle? _renderedWorldlineUploadButtonStyle;
    private static readonly WorldlineBannerState WorldlineBannerState = new();
    private static CanvasLayer? _postCombatWorldlineLayer;
    private static PanelContainer? _postCombatWorldlinePanel;
    private static Label? _postCombatWorldlineLabel;
    private static Button? _postCombatWorldlineUploadButton;
    private static Button? _postCombatWorldlineCloseButton;
    private static SolverButtonStyle? _renderedPostCombatUploadButtonStyle;
    private static Viewport? _postCombatViewport;
    private static string? _activeFeedbackPromptKey;
    private static FeedbackUploadOutcome _feedbackUploadOutcome;
    private static string? _activeWorldlinePromptKey;
    private static FeedbackUploadOutcome _worldlineUploadOutcome;
    private static bool _feedbackUploadInProgress;
    private static bool _feedbackUploadDialogOpen;
    private static HBoxContainer? _theftPolicyControls;
    private static Button? _preserveResourcesButton;
    private static Button? _letEscapeButton;
    private static bool _collapsed;
    private static bool _settingsVisible;
    private static bool _potionStrategyVisible;
    private static bool _deployQueued;
    private static bool _detailsVisible;
    private static bool _dragging;
    private static bool _resizing;
    private static bool _layoutQueued;
    private static SolverButtonStyle? _renderedExecuteButtonStyle;
    private static SolverButtonStyle? _renderedAdoptRouteButtonStyle;
    private static SolverTheftPolicy? _renderedTheftPolicy;
    private static SolverOverlaySnapshot? _lastSnapshot;
    private static SolverOverlaySnapshot? _preliminarySnapshot;
    private static SolverOverlaySnapshot? _searchBestSnapshot;
    private static PotionRewardOutlook _searchPotionRewardOutlook;
    private static BattleDamageSnapshot? _searchBattleDamage;
    private static string? _lastMessageText;
    private static int _lastSearchingTurn;
    private static bool _lastSearchDeployWhenReady;
    private static long _lastReviewedWorldlinesBeforeSearch;
    private static double _lastSearchProgressRatio;
    private static double _shownSearchProgressRatio;
    private static double _reportedSearchElapsedSeconds;
    private static double _shownSearchElapsedSeconds;
    private static double _searchRequestBudgetSeconds;
    private static long _reviewedWorldlinesTarget;
    private static double _shownReviewedWorldlines;
    private static double _targetWorldlinesPerSecond;
    private static double _shownWorldlinesPerSecond;
    private static long _lastProgressReviewedWorldlines;
    private static long _lastProgressElapsedMilliseconds;
    private static SolverOverlayPresentation _presentation = SolverOverlayPresentation.Searching;
    private static int _lastDeploymentTurn;
    private static int _lastDeploymentActionCount;
    private static bool _lastDeploymentEndedTurn;
    private static bool _waitingForNextTurnPlan;
    private static bool _themeRefreshQueued;
    private const int MaxDeferredLayoutPassesPerFrame = 4;
    private static Callable _deferredLayout;
    private static int _remainingLayoutPasses;
    private static ulong _lastDeferredLayoutFrame = ulong.MaxValue;
    private static int _deferredLayoutPassesInFrame;
    private static bool _layoutPendingNextFrame;
    private static long _lastResizeLayoutAt;
    private static BossHpRelief _activeBossHpRelief;
    private static Vector2 _dragOffset;
    private static ResizeEdge _activeResizeEdge = ResizeEdge.BottomRight;
    private static Vector2 _resizeStartMousePosition;
    private static Vector2 _resizeStartPrimarySize;
    private static Vector2? _customPanelSize;
    private static Vector2 _panelPosition = new(SolverUiTokens.Size.PanelMargin, SolverUiTokens.Size.PanelMargin);
    private static Vector2 _requestedPanelPosition = new(SolverUiTokens.Size.PanelMargin, SolverUiTokens.Size.PanelMargin);

    // Ctrl+F9 的隐藏意图跨战斗保持，图层每次呈现均采用该状态。
    private static bool _userHiddenFromShortcut;
    // 战斗（重）开始后，是否仍需要在可操作边界初始化一次界面。
    private static bool _initializationPending = true;

    public static bool IsVisible
        => _layer != null && GodotObject.IsInstanceValid(_layer) && _layer.Visible;

    internal static bool InitializationPending => _initializationPending;

    /// <summary>
    /// 战斗生命周期重置后，要求界面在下一个可操作边界重新初始化；
    /// <see cref="_userHiddenFromShortcut"/> 独立保存快捷键隐藏意图。
    /// </summary>
    internal static void MarkInitializationPending()
    {
        _initializationPending = true;
        ResetFeedbackUploadState();
    }

    private static void ResetFeedbackUploadState()
    {
        _activeFeedbackPromptKey = null;
        _feedbackUploadOutcome = FeedbackUploadOutcome.None;
        _activeWorldlinePromptKey = null;
        _worldlineUploadOutcome = FeedbackUploadOutcome.None;
    }

    internal static bool TheftPolicyVisibleForTesting
        => _theftPolicyControls != null
            && GodotObject.IsInstanceValid(_theftPolicyControls)
            && _theftPolicyControls.Visible;
    internal static bool UnexpectedReplanWarningVisibleForTesting
        => _feedbackBanner?.Visible == true
            && _feedbackBannerLabel?.Text.Contains("计划外重算", StringComparison.Ordinal) == true
            && _feedbackBannerLabel.Text.Contains(
                SolverUiTokens.BugReportUploadInstruction,
                StringComparison.Ordinal);
    internal static bool WorldlineBannerVisibleForTesting
        => _worldlineBanner?.Visible == true;
    internal static bool PostCombatWorldlineBarVisibleForTesting
        => _postCombatWorldlineLayer != null
            && GodotObject.IsInstanceValid(_postCombatWorldlineLayer)
            && _postCombatWorldlineLayer.Visible
            && _postCombatWorldlinePanel?.Visible == true;
    internal static bool FeedbackQuickSubmitButtonVisibleForTesting
        => (_feedbackBanner?.Visible == true && _feedbackUploadButton?.Visible == true)
            || (_worldlineBanner?.Visible == true && _worldlineUploadButton?.Visible == true);
    internal static string? ExecuteButtonTextForTesting => _executeButton?.Text;
    internal static bool ExecuteButtonDisabledForTesting => _executeButton?.Disabled ?? true;
    internal static void PressExecuteButtonForTesting()
        => _executeButton!.EmitSignal(BaseButton.SignalName.Pressed);
    internal static string? StopSearchButtonTextForTesting => _stopSearchButton?.Text;
    internal static bool StopSearchButtonDisabledForTesting => _stopSearchButton?.Disabled ?? true;
    internal static string? AdoptRouteButtonTextForTesting => _adoptRouteButton?.Text;
    internal static bool AdoptRouteButtonDisabledForTesting => _adoptRouteButton?.Disabled ?? true;
    internal static SolverOverlayPresentation PresentationForTesting => _presentation;
    internal static string? RouteHeadingForTesting => _routeHeadingLabel?.Text;
    internal static string? RewardOutcomeTextForTesting => _rewardOutcomeLabel?.Visible == true
        ? _rewardOutcomeLabel.Text : null;
    internal static string? HpOutcomeTextForTesting => _hpOutcomeLabel?.Text;
    internal static bool MessageWrappingEnabledForTesting
        => _summaryText is { FitContent: true, AutowrapMode: TextServer.AutowrapMode.WordSmart };
    internal static bool UploadProgressConfiguredForTesting
        => EnsureSettingsPanel()?.UploadProgressConfiguredForTesting == true;
    internal static bool SearchCompletionNotificationSettingsConfiguredForTesting
        => EnsureSettingsPanel()?.SearchCompletionNotificationSettingsConfiguredForTesting == true;
    internal static bool SettingsTabsConfiguredForTesting
        => EnsureSettingsPanel()?.SettingsTabsConfiguredForTesting == true;
    internal static bool VisualSettingsConfiguredForTesting
        => EnsureSettingsPanel()?.VisualSettingsConfiguredForTesting == true;
    internal static bool BossHpStrategySettingsConfiguredForTesting
        => EnsureSettingsPanel()?.BossHpStrategySettingsConfiguredForTesting == true;
    internal static bool AcceptableBattleHpLossSettingsConfiguredForTesting
        => EnsureSettingsPanel()?.AcceptableBattleHpLossSettingsConfiguredForTesting == true;
    internal static bool ResizeUiConfiguredForTesting
        => _rightResizeHandle != null
            && _bottomResizeHandle != null
            && _cornerResizeHandle is TextureRect { Texture: not null }
            && _body?.SizeFlagsVertical == Control.SizeFlags.ExpandFill
            && _routeScroll?.SizeFlagsVertical == Control.SizeFlags.ExpandFill;
    internal static bool PotionStrategyUiConfiguredForTesting
    {
        get
        {
            if (_potionStrategyButton == null)
                return false;
            SolverPotionStrategyPanel? panel = EnsurePotionStrategyPanel();
            if (panel == null)
                return false;
            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            if (combat != null && CombatManager.Instance.IsInProgress && panel.RowCountForTesting == 0)
                panel.Refresh(combat, SolverController.IsDeploying);
            return panel is
            {
                RowCountForTesting: > 0,
                RowsUseIconAndTextForTesting: true,
                UsesGridCardsForTesting: true,
                IsSlimForTesting: true,
                HasPresetControlsForTesting: true,
            };
        }
    }
    internal static bool PerformanceHintVisibleForTesting => false;
    internal static bool SpeedXWarningVisibleForTesting => _speedXWarningButton?.Visible == true;
    internal static bool SearchLimitHintVisibleForTesting => false;
    internal static bool BossHpStrategyHintVisibleForTesting
        => _bossHpStrategyHintButton?.Visible == true;
    internal static string? BossHpStrategyHintTextForTesting => _bossHpStrategyHintButton?.Text;
    internal static string? ReviewSummaryTextForTesting => _reviewText?.Text;
    internal static string? SearchSummaryTextForTesting
        => _presentation == SolverOverlayPresentation.Searching
            ? _searchDetailText?.Text
            : _summaryText?.Text;
    internal static string? SearchHeadlineTextForTesting => _searchHeadlineLabel?.Text;
    internal static string? SearchStatsTextForTesting => _progressText?.Text;
    internal static double SearchProgressRatioForTesting => _lastSearchProgressRatio;
    internal static double ShownSearchProgressRatioForTesting => _shownSearchProgressRatio;
    internal static double ShownWorldlinesPerSecondForTesting => _shownWorldlinesPerSecond;

    internal static void SettleSearchReadoutsForTesting()
        => EaseSearchReadouts(1d);
    internal static bool ExercisePerformanceHintForTesting()
        => !PerformanceHintVisibleForTesting;

    internal static bool ExerciseGuidanceHintsForTesting()
    {
        if (_speedXWarningButton == null)
            return false;
        SolverSettingsData originalSettings = SolverSettings.Current;
        try
        {
            SolverSettings.Update(SolverSettings.RoundTripForTesting(originalSettings with
            {
                ShowSpeedXWarning = true,
            }));
            RefreshGuidanceHints(speedXPresentForTesting: false);
            bool hiddenWhenAbsent = !SpeedXWarningVisibleForTesting;
            RefreshGuidanceHints(speedXPresentForTesting: true);
            bool visibleWhenPresent = SpeedXWarningVisibleForTesting
                && _speedXWarningButton.Text == SolverText.Get(SpeedXWarningText);
            _speedXWarningButton.EmitSignal(Button.SignalName.Pressed);
            bool speedXDismissed = !SolverSettings.Current.ShowSpeedXWarning
                && !SpeedXWarningVisibleForTesting;
            SolverSettingsData roundTripped = SolverSettings.RoundTripForTesting(SolverSettings.Current);
            return hiddenWhenAbsent && visibleWhenPresent
                && speedXDismissed
                && !roundTripped.ShowSpeedXWarning;
        }
        finally
        {
            SolverSettings.Update(originalSettings);
            RefreshGuidanceHints();
        }
    }

    internal static bool ExerciseSearchLimitHintForTesting()
        => SolverOverlaySnapshot.BuildSearchLimitWarning(SearchBoundaryReason.TimeLimit) == null
            && SolverOverlaySnapshot.BuildSearchLimitWarning(SearchBoundaryReason.NodeLimit) == null
            && SolverOverlaySnapshot.BuildSearchLimitWarning(SearchBoundaryReason.None) == null
            && !SearchLimitHintVisibleForTesting;

    internal static bool ExerciseBossHpStrategyHintForTesting()
    {
        if (_bossHpStrategyHintButton == null)
            return false;
        SolverSettingsData originalSettings = SolverSettings.Current;
        BossHpRelief originalRelief = _activeBossHpRelief;
        try
        {
            SolverSettings.ApplyForTesting(originalSettings with
            {
                ActTransitionBossHpStrategy = BossHpStrategy.ProgressionFirst,
                FinalBossHpStrategy = BossHpStrategy.MinimizeHpLoss,
                ShowActTransitionBossHpStrategyHint = true,
                ShowFinalBossHpStrategyHint = true,
            });
            _activeBossHpRelief = BossHpRelief.ActClearHeal;
            RefreshBossHpStrategyHint();
            bool actTransitionText = BossHpStrategyHintVisibleForTesting
                && _bossHpStrategyHintButton.Text.Contains("第一、二幕", StringComparison.Ordinal)
                && _bossHpStrategyHintButton.Text.Contains("通关优先", StringComparison.Ordinal)
                && _bossHpStrategyHintButton.Text.Contains("80%", StringComparison.Ordinal);

            SolverSettings.ApplyForTesting(SolverSettings.Current with
            {
                ShowActTransitionBossHpStrategyHint = false,
            });
            RefreshBossHpStrategyHint();
            bool actTransitionDismissed = !BossHpStrategyHintVisibleForTesting;

            _activeBossHpRelief = BossHpRelief.RunEnding;
            RefreshBossHpStrategyHint();
            bool finalIndependent = BossHpStrategyHintVisibleForTesting
                && _bossHpStrategyHintButton.Text.Contains("最终 Boss", StringComparison.Ordinal)
                && _bossHpStrategyHintButton.Text.Contains("最低战损", StringComparison.Ordinal);
            return actTransitionText && actTransitionDismissed && finalIndependent;
        }
        finally
        {
            SolverSettings.ApplyForTesting(originalSettings);
            _activeBossHpRelief = originalRelief;
            RefreshBossHpStrategyHint();
        }
    }
    internal static bool ExercisePotionStrategyUiForTesting()
    {
        if (_potionStrategyButton == null || EnsurePotionStrategyPanel() is not { } panel)
            return false;
        bool original = _potionStrategyVisible;
        if (!original)
            TogglePotionStrategy();
        bool opened = _potionStrategyVisible
            && panel.Visible
            && ReferenceEquals(panel.GetParent(), _layer);
        if (!original)
            TogglePotionStrategy();
        return opened && _potionStrategyVisible == original;
    }
    internal static bool ExerciseVisibilityShortcutForTesting()
    {
        if (_inputBridge == null || _layer == null)
            return false;
        bool originalVisible = _layer.Visible;
        bool originalHidden = _userHiddenFromShortcut;
        bool originalPending = _initializationPending;
        InputEventKey wrong = new() { Pressed = true, CtrlPressed = true, Keycode = Key.F8 };
        InputEventKey repeated = new() { Pressed = true, Echo = true, CtrlPressed = true, Keycode = Key.F9 };
        InputEventKey shortcut = new() { Pressed = true, CtrlPressed = true, Keycode = Key.F9 };
        try
        {
            _userHiddenFromShortcut = false;
            ShowLayer();
            bool ignored = !_inputBridge.Handle(wrong) && !_inputBridge.Handle(repeated)
                && _layer.Visible;
            bool first = _inputBridge.Handle(shortcut) && !_layer.Visible;
            // 覆盖已有图层刷新、初始化请求和新图层的默认可见性。
            bool survivesRender = ShowLayerRespectsShortcutHideForTesting();
            bool second = _inputBridge.Handle(shortcut) && _layer.Visible;
            return ignored && first && survivesRender && second;
        }
        finally
        {
            _userHiddenFromShortcut = originalHidden;
            _initializationPending = originalPending;
            _layer.Visible = originalVisible;
        }
    }
    /// <summary>
    /// 验证隐藏意图在呈现、初始化请求和图层重建边界持续生效。
    /// </summary>
    private static bool ShowLayerRespectsShortcutHideForTesting()
    {
        if (!_userHiddenFromShortcut || _layer == null)
            return false;
        ShowLayer();
        if (_layer.Visible)
            return false;
        // 初始化请求与快捷键隐藏意图分别维护。
        MarkInitializationPending();
        ShowLayer();
        if (_layer.Visible || InitializationPending)
            return false;
        CanvasLayer originalLayer = _layer;
        using CanvasLayer replacement = new();
        try
        {
            _layer = replacement;
            ShowLayer();
            return !_layer.Visible;
        }
        finally
        {
            _layer = originalLayer;
        }
    }
    internal static float OverlayOpacityForTesting => _panel?.Modulate.A ?? 1f;
    internal static int? CurrentSnapshotTurnForTesting => _lastSnapshot?.StartTurnNumber;
    internal static SolverOverlayTheme ActiveThemeForTesting => SolverUiTokens.IsLightTheme
        ? SolverOverlayTheme.Light
        : SolverOverlayTheme.Dark;
    internal static bool ExerciseUploadCompletionTransitionForTesting()
        => EnsureSettingsPanel()?.ExerciseUploadCompletionTransitionForTesting() == true;
    internal static bool ExercisePerformancePresetPersistenceForTesting()
        => EnsureSettingsPanel()?.ExercisePerformancePresetPersistenceForTesting() == true;
    internal static bool ExerciseSettingsTabSwitchingForTesting()
        => EnsureSettingsPanel()?.ExerciseSettingsTabSwitchingForTesting() == true;
    internal static bool ExerciseSearchCompletionNotificationPolicyForTesting()
        => EnsureSettingsPanel()?.ExerciseSearchCompletionNotificationPolicyForTesting() == true;
    internal static bool ExerciseVisualSettingsForTesting()
        => EnsureSettingsPanel()?.ExerciseVisualSettingsForTesting() == true;
    internal static bool ExerciseBossHpStrategySettingsForTesting()
        => EnsureSettingsPanel()?.ExerciseBossHpStrategySettingsForTesting() == true;
    internal static bool ExerciseAcceptableBattleHpLossSettingsForTesting()
    {
        SolverSettingsData original = SolverSettings.Current;
        try
        {
            SolverSettings.ApplyForTesting(SolverSettings.RoundTripForTesting(original with
            {
                AcceptableBattleHpLoss = 17,
                GrowthBudgets = new GrowthValues(Feed: 3, GeneticAlgorithm: 2),
            }));
            EnsureSettingsPanel()?.Reload();
            return AcceptableBattleHpLossSettingsConfiguredForTesting;
        }
        finally
        {
            SolverSettings.ApplyForTesting(original);
            _settingsPanel?.Reload();
        }
    }

    internal static async Task<bool> ExerciseOverlayResizePersistenceForTestingAsync()
    {
        if (_panel == null || _viewport == null)
            return false;
        SolverSettingsData originalSettings = SolverSettings.Current;
        Vector2 originalPosition = _panelPosition;
        Vector2 originalRequestedPosition = _requestedPanelPosition;
        Vector2? originalCustomSize = _customPanelSize;
        bool originalCollapsed = _collapsed;
        bool originalSettingsVisible = _settingsVisible;
        bool originalPotionStrategyVisible = _potionStrategyVisible;
        try
        {
            await WaitForResponsiveLayoutForTestingAsync();
            Vector2 viewportSize = _viewport.GetVisibleRect().Size;
            Vector2 testPosition = new(
                SolverUiTokens.Size.PanelMargin,
                SolverUiTokens.Size.PanelMargin);
            Vector2 contentMinimum = _panel.GetCombinedMinimumSize();
            Vector2 testSize = new(
                Math.Max(SolverSettings.MinimumOverlayWidth, contentMinimum.X) + 80f,
                Math.Max(SolverSettings.MinimumOverlayHeight, contentMinimum.Y) + 60f);
            float edge = SolverUiTokens.Size.ResizeEdgeThickness;
            if (viewportSize.X < testPosition.X + testSize.X + edge
                || viewportSize.Y < testPosition.Y + testSize.Y + edge)
            {
                return false;
            }

            Vector2 movedPosition = new(edge + 80f, edge + 80f);
            SolverSettings.SetOverlayPosition(movedPosition);
            SolverSettings.Load();
            bool savedPositionRestored = IsNear(
                SolverSettings.OverlayPosition ?? Vector2.Zero, movedPosition);
            _panelPosition = testPosition;
            _requestedPanelPosition = testPosition;
            _dragging = true;
            (_inputBridge ?? throw new InvalidOperationException("Overlay input bridge is missing."))
                ._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false });
            SolverSettings.Load();
            bool releasedPositionSaved = IsNear(
                SolverSettings.OverlayPosition ?? Vector2.Zero, testPosition);
            SolverSettingsData persisted = SolverSettings.RoundTripForTesting(originalSettings with
            {
                OverlayPositionX = testPosition.X,
                OverlayPositionY = testPosition.Y,
                OverlayWidth = testSize.X,
                OverlayHeight = testSize.Y,
            });
            SolverSettings.ApplyForTesting(persisted);
            _panelPosition = SolverSettings.OverlayPosition
                ?? throw new InvalidOperationException("Round-tripped overlay position was not restored.");
            _requestedPanelPosition = _panelPosition;
            _customPanelSize = SolverSettings.OverlaySize
                ?? throw new InvalidOperationException("Round-tripped overlay size was not restored.");
            _settingsVisible = false;
            _potionStrategyVisible = false;
            SetCollapsed(false);
            await WaitForResponsiveLayoutForTestingAsync();
            bool expanded = IsNear(_panel.Size, testSize) && _cornerResizeHandle?.Visible == true;
            Vector2 roomyViewport = viewportSize + new Vector2(200f, 200f);
            _panelPosition = movedPosition;
            _requestedPanelPosition = movedPosition;
            ApplyPanelBounds(roomyViewport, testSize.X, testSize.Y);
            bool positionRestored = IsNear(_panelPosition, movedPosition);
            ApplyPanelBounds(roomyViewport, roomyViewport.X - edge * 2f, roomyViewport.Y - edge * 2f);
            ApplyPanelBounds(roomyViewport, testSize.X, testSize.Y);
            bool positionSurvivedClamp = IsNear(_panelPosition, movedPosition);
            _panelPosition = testPosition;
            _requestedPanelPosition = testPosition;
            ApplyResponsiveLayout();

            SetCollapsed(true);
            await WaitForResponsiveLayoutForTestingAsync();
            Vector2 collapsedMinimum = _panel.GetCombinedMinimumSize();
            bool collapsed = Math.Abs(
                    _panel.Size.X
                    - Math.Clamp(
                        SolverUiTokens.Size.CollapsedWidth,
                        Math.Min(collapsedMinimum.X, viewportSize.X),
                        viewportSize.X)) < 0.5f
                && Math.Abs(
                    _panel.Size.Y
                    - Math.Clamp(
                        SolverUiTokens.Size.CollapsedHeight,
                        Math.Min(collapsedMinimum.Y, viewportSize.Y),
                        viewportSize.Y)) < 0.5f
                && _cornerResizeHandle?.Visible == false;

            SetCollapsed(false);
            await WaitForResponsiveLayoutForTestingAsync();
            bool restored = IsNear(_panel.Size, testSize);
            Vector2 calculationLimit = testSize + new Vector2(200f, 200f);
            bool directionsCorrect = IsNear(
                    ResizePanelSize(
                        ResizeEdge.Right,
                        testSize,
                        new Vector2(40f, 30f),
                        contentMinimum,
                        calculationLimit),
                    testSize + new Vector2(40f, 0f))
                && IsNear(
                    ResizePanelSize(
                        ResizeEdge.Bottom,
                        testSize,
                        new Vector2(40f, 30f),
                        contentMinimum,
                        calculationLimit),
                    testSize + new Vector2(0f, 30f))
                && IsNear(
                    ResizePanelSize(
                        ResizeEdge.BottomRight,
                        testSize,
                        new Vector2(40f, 30f),
                        contentMinimum,
                        calculationLimit),
                    testSize + new Vector2(40f, 30f));
            _potionStrategyVisible = true;
            ApplyContentVisibility();
            ApplyResponsiveLayout();
            await WaitForResponsiveLayoutForTestingAsync();
            bool floatingPotionKeptPrimaryWidth = IsNear(_panel.Size, testSize)
                && _potionStrategyPanel?.Visible == true
                && ReferenceEquals(_potionStrategyPanel.GetParent(), _layer)
                && _customPanelSize == testSize
                && SolverSettings.OverlaySize == testSize;
            bool passed = savedPositionRestored && releasedPositionSaved && expanded && positionRestored
                && positionSurvivedClamp && collapsed && restored && directionsCorrect
                && floatingPotionKeptPrimaryWidth;
            if (!passed)
            {
                Entry.Logger.Info(
                    $"[CombatSolver/Test] UI_RESIZE_ASSERT disk_position={savedPositionRestored} " +
                    $"release_position={releasedPositionSaved} " +
                    $"expanded={expanded} position={positionRestored} clamp={positionSurvivedClamp} collapsed={collapsed} " +
                    $"restored={restored} directions={directionsCorrect} " +
                    $"floating_potion={floatingPotionKeptPrimaryWidth} " +
                    $"panel_size={_panel.Size.X:F1}x{_panel.Size.Y:F1} " +
                    $"panel_min={_panel.GetCombinedMinimumSize().X:F1}x{_panel.GetCombinedMinimumSize().Y:F1} " +
                    $"body_min={_body?.GetCombinedMinimumSize().X:F1}x{_body?.GetCombinedMinimumSize().Y:F1} " +
                    $"route_min={_routeScroll?.GetCombinedMinimumSize().X:F1}x{_routeScroll?.GetCombinedMinimumSize().Y:F1} " +
                    $"custom_size={_customPanelSize?.X:F1}x{_customPanelSize?.Y:F1}");
            }
            return passed;
        }
        finally
        {
            SolverSettings.Update(originalSettings);
            _panelPosition = originalPosition;
            _requestedPanelPosition = originalRequestedPosition;
            _customPanelSize = originalCustomSize;
            _settingsVisible = originalSettingsVisible;
            _potionStrategyVisible = originalPotionStrategyVisible;
            SetCollapsed(originalCollapsed);
            ApplyContentVisibility();
            ApplyResponsiveLayout();
            await WaitForResponsiveLayoutForTestingAsync();
        }
    }

    private static async Task WaitForResponsiveLayoutForTestingAsync()
    {
        if (_panel == null || !GodotObject.IsInstanceValid(_panel))
            return;
        SceneTree tree = _panel.GetTree();
        await _panel.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        await _panel.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
    }

    private static bool IsNear(Vector2 left, Vector2 right)
        => Math.Abs(left.X - right.X) < 0.5f
            && Math.Abs(left.Y - right.Y) < 0.5f;

    public static void Show(Node host, string text)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _lastSnapshot = null;
        _preliminarySnapshot = null;
        _lastMessageText = text;
        EnsureCreated(host);
        _deployQueued = false;
        SetStatus(SolverText.Get("求解器消息"), TextMuted);
        SetCurrentBossHpStrategyHint();
        SetReviewText(null);
        const string legacyTitle = "[b]战斗路线求解器[/b]\n";
        const string englishTitle = "[b]CombatSolver[/b]\n";
        SetMessageContent(text.StartsWith(legacyTitle, StringComparison.Ordinal) ? text[legacyTitle.Length..]
            : text.StartsWith(englishTitle, StringComparison.Ordinal) ? text[englishTitle.Length..] : text);
        ShowLayer();
        RefreshControls();
    }

    public static void ShowDisabled(Node host)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _lastSnapshot = null;
        _preliminarySnapshot = null;
        _lastMessageText = null;
        EnsureCreated(host);
        _deployQueued = false;
        SetStatus(SolverText.Get("求解器已禁用"), TextMuted);
        SetBossHpStrategyHint(BossHpRelief.None);
        SetReviewText(null);
        SetMessageContent(SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]自动搜索和路线执行已暂停。[/color]"));
        ShowLayer();
        RefreshControls();
    }

    public static void ShowSearchStopped(Node host)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _preliminarySnapshot = null;
        _lastMessageText = null;
        EnsureCreated(host);
        _deployQueued = false;
        SetSearchCardMode(searching: false);
        SetStatus(SolverText.Get("计算已停止"), Danger);
        SetCurrentBossHpStrategyHint();
        SetReviewText(null);
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = false;
        if (_searchBestSnapshot == null && _lastSnapshot == null)
        {
            SetMessageContent(
                SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}]本回合计算已停止。可手动开始计算；进入下一回合后是否自动计算由设置决定。[/color]"));
        }
        else if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.WarningHex}]计算已停止；下方保留停止时已经得到的当前候选路线。[/color]");
        }
        ShowLayer();
        RefreshControls();
    }

    public static void ShowManualCalculationReady(Node host, bool hasPreviousCalculation)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _lastSnapshot = null;
        _preliminarySnapshot = null;
        _searchBestSnapshot = null;
        _lastMessageText = null;
        EnsureCreated(host);
        _deployQueued = false;
        SetStatus(SolverText.Get("等待手动计算"), TextMuted);
        SetCurrentBossHpStrategyHint();
        SetReviewText(null);
        SetMessageContent(
            SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]自动计算已关闭。点击“{(hasPreviousCalculation ? SolverText.Get("重新计算") : SolverText.Get("开始计算"))}”生成当前回合路线。[/color]"));
        ShowLayer();
        RefreshControls();
    }

    public static void ShowRetainedRoute(Node host)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        EnsureCreated(host);
        if (_lastSnapshot == null)
            throw new InvalidOperationException("保留路线必须先显示对应的搜索结果。");
        _preliminarySnapshot = null;
        _presentation = SolverOverlayPresentation.Ready;
        _deployQueued = false;
        bool current = SolverController.CanExecuteCurrentTurn;
        SetSearchCardMode(searching: false);
        SetStatus(
            SolverText.Get(current ? "路线已保留" : "历史路线（仅供参考）"),
            current ? Accent : TextMuted,
            _lastSnapshot.StatusContextText ?? SolverText.Format($"第 {_lastSnapshot.StartTurnNumber} 回合"));
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get(current ? "已保存路线" : "已保存路线（已过期）");
        ShowLayer();
        RefreshControls();
    }

    public static void ShowPotionRewardSettingChanged(Node host)
        => Show(host, SolverText.Get("药水奖励预测设置已更改，请重新计算路线。"));

    public static void ShowProgress(
        SolverProgress progress,
        bool deployWhenReady,
        long reviewedWorldlinesBeforeSearch,
        SolverOverlaySnapshot? bestSnapshot = null)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        _presentation = SolverOverlayPresentation.Searching;
        _waitingForNextTurnPlan = false;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer) || !_layer.Visible)
            return;
        _deployQueued = deployWhenReady;
        _lastSearchDeployWhenReady = deployWhenReady;
        _lastReviewedWorldlinesBeforeSearch = reviewedWorldlinesBeforeSearch;
        _preliminarySnapshot = null;
        if (bestSnapshot != null)
        {
            _searchBestSnapshot = bestSnapshot;
            PopulateRoute(bestSnapshot, resetScroll: false);
            if (bestSnapshot.RewardOutcomeText == null)
                ShowSearchPotionReward();
        }
        string phaseText = SearchPhaseText.Format(progress.PhaseKind, progress.PhaseFocusTurn);
        SetStatus(SolverText.Get("后台计算中"), Accent);
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("求解器当前考虑（尚未验证）");
        double reportedElapsedSeconds = progress.ElapsedMilliseconds / 1000d;
        // Elapsed time only runs backwards when a new request reports without ShowSearching first
        // (turn-setup searches); restart the clock there instead of holding the old request's time.
        _shownSearchElapsedSeconds = reportedElapsedSeconds < _reportedSearchElapsedSeconds
            ? reportedElapsedSeconds
            : Math.Max(_shownSearchElapsedSeconds, reportedElapsedSeconds);
        _reportedSearchElapsedSeconds = reportedElapsedSeconds;
        _searchRequestBudgetSeconds = progress.RequestBudgetMilliseconds / 1000d;
        long reviewedWorldlines = reviewedWorldlinesBeforeSearch + progress.ReviewedWorldlines;
        _reviewedWorldlinesTarget = reviewedWorldlines;
        // The rolling count starts at this search's baseline and never runs backwards; a lower total
        // means a new combat, which snaps instead of rolling down.
        _shownReviewedWorldlines = Math.Clamp(
            _shownReviewedWorldlines,
            Math.Min(reviewedWorldlinesBeforeSearch, reviewedWorldlines),
            reviewedWorldlines);
        if (progress.ElapsedMilliseconds < _lastProgressElapsedMilliseconds)
        {
            _shownWorldlinesPerSecond = 0d;
            _targetWorldlinesPerSecond = 0d;
            _lastProgressReviewedWorldlines = 0L;
            _lastProgressElapsedMilliseconds = 0L;
        }
        long deltaWorldlines = progress.ReviewedWorldlines - _lastProgressReviewedWorldlines;
        long deltaMs = progress.ElapsedMilliseconds - _lastProgressElapsedMilliseconds;
        if (_lastProgressElapsedMilliseconds == 0L || deltaMs >= 100)
        {
            double instantSpeed = Math.Max(0d, (double)deltaWorldlines / (Math.Max(50L, deltaMs) / 1000d));
            _targetWorldlinesPerSecond = _targetWorldlinesPerSecond > 0d && _lastProgressElapsedMilliseconds > 0L
                ? Math.Max(0d, 0.35d * instantSpeed + 0.65d * _targetWorldlinesPerSecond)
                : instantSpeed;
            _lastProgressReviewedWorldlines = progress.ReviewedWorldlines;
            _lastProgressElapsedMilliseconds = progress.ElapsedMilliseconds;
        }
        SetReviewText(null);
        SetSearchCardMode(searching: true);
        RenderSearchHeadline();
        RenderSearchElapsed();
        RenderSearchDetail(phaseText, _searchBestSnapshot, deployWhenReady);
        if (_searchProgressBar != null)
        {
            _searchProgressBar.Visible = true;
            double currentRatio = progress.RequestBudgetMilliseconds > 0
                ? Math.Clamp(
                    progress.ElapsedMilliseconds / (double)progress.RequestBudgetMilliseconds,
                    0d,
                    ActiveSearchProgressMaximum)
                : Math.Clamp(
                    progress.ExpandedNodes / (double)Math.Max(1, progress.MaxNodes),
                    0d,
                    1d);
            _lastSearchProgressRatio = Math.Max(_lastSearchProgressRatio, currentRatio);
            _searchProgressBar.MaxValue = 1d;
            _searchProgressBar.Value = _shownSearchProgressRatio;
        }
        RefreshControls();
    }

    internal static void AdvanceSearchReadouts(double delta)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (_layoutPendingNextFrame)
        {
            _layoutPendingNextFrame = false;
            QueueResponsiveLayout();
        }
        if (!SearchReadoutsActive())
            return;
        // Between progress reports the elapsed clock runs on frame time, but never more than a short
        // lead past the last report: a stalled or throttled search must not look like it kept going.
        if (_progressText != null && GodotObject.IsInstanceValid(_progressText) && _progressText.Visible)
        {
            _shownSearchElapsedSeconds = Math.Max(
                _shownSearchElapsedSeconds,
                Math.Min(
                    _shownSearchElapsedSeconds + Math.Max(0d, delta),
                    _reportedSearchElapsedSeconds + MaxElapsedClockLeadSeconds));
            RenderSearchElapsed();
        }
        EaseSearchReadouts(SolverUiMotion.Blend(delta, SolverUiMotion.ReadoutTimeConstantSeconds));
    }

    private static bool SearchReadoutsActive()
        => _presentation == SolverOverlayPresentation.Searching
            && _layer != null && GodotObject.IsInstanceValid(_layer) && _layer.Visible;

    private static void RenderSearchHeadline()
    {
        if (_searchHeadlineLabel == null)
            return;
        long shown = (long)Math.Round(_shownReviewedWorldlines);
        long speed = (long)Math.Round(_shownWorldlinesPerSecond);
        string text = speed > 0
            ? SolverText.Format($"已查阅 {shown:N0} 条世界线（{speed:N0} 条/s）")
            : SolverText.Format($"已查阅 {shown:N0} 条世界线");
        if (!string.Equals(_searchHeadlineLabel.Text, text, StringComparison.Ordinal))
            _searchHeadlineLabel.Text = text;
    }

    private static void RenderSearchElapsed()
    {
        if (_progressText == null)
            return;
        string text = SolverText.Format($"已用 {_shownSearchElapsedSeconds:F1} s");
        if (!string.Equals(_progressText.Text, text, StringComparison.Ordinal))
            _progressText.Text = text;
    }

    private static void RenderSearchDetail(
        string phaseText,
        SolverOverlaySnapshot? bestSnapshot,
        bool deployWhenReady)
    {
        if (_searchDetailText == null)
            return;
        string text = $"[color={SolverUiTokens.Palette.AccentHex}]{phaseText}[/color]";
        if (bestSnapshot is { } snapshot && !string.IsNullOrWhiteSpace(snapshot.SummaryText))
            text += $"  ·  {SolverUiTokens.AdaptRichTextToActiveTheme(snapshot.SummaryText)}";
        if (deployWhenReady)
            text += $"  ·  [color={SolverUiTokens.Palette.WarningHex}]{SolverText.Get("已排队执行")}[/color]";
        if (!string.Equals(_searchDetailText.Text, text, StringComparison.Ordinal))
            _searchDetailText.Text = text;
    }

    private static void EaseSearchReadouts(double blend)
    {
        // With a time budget the bar tracks the running clock, so it keeps creeping forward between
        // reports instead of stepping; the reported ratio remains the floor.
        double progressTarget = _searchRequestBudgetSeconds > 0d
            ? Math.Max(
                _lastSearchProgressRatio,
                Math.Clamp(_shownSearchElapsedSeconds / _searchRequestBudgetSeconds, 0d, ActiveSearchProgressMaximum))
            : _lastSearchProgressRatio;
        if (_searchProgressBar != null && GodotObject.IsInstanceValid(_searchProgressBar)
            && _searchProgressBar.Visible && _shownSearchProgressRatio != progressTarget)
        {
            _shownSearchProgressRatio = SolverUiMotion.Approach(
                _shownSearchProgressRatio,
                progressTarget,
                blend,
                0.0005d);
            _searchProgressBar.Value = _shownSearchProgressRatio;
        }
        if (_shownReviewedWorldlines == _reviewedWorldlinesTarget
            && _shownWorldlinesPerSecond == _targetWorldlinesPerSecond)
        {
            return;
        }
        long beforeWorldlines = (long)Math.Round(_shownReviewedWorldlines);
        long beforeSpeed = (long)Math.Round(_shownWorldlinesPerSecond);
        _shownReviewedWorldlines = SolverUiMotion.Approach(
            _shownReviewedWorldlines,
            _reviewedWorldlinesTarget,
            blend,
            0.5d);
        _shownWorldlinesPerSecond = SolverUiMotion.Approach(
            _shownWorldlinesPerSecond,
            _targetWorldlinesPerSecond,
            blend,
            0.5d);
        if (_searchHeadlineLabel != null && GodotObject.IsInstanceValid(_searchHeadlineLabel) && _searchHeadlineLabel.Visible
            && ((long)Math.Round(_shownReviewedWorldlines) != beforeWorldlines
                || (long)Math.Round(_shownWorldlinesPerSecond) != beforeSpeed))
        {
            RenderSearchHeadline();
        }
    }

    public static void ShowSearching(
        Node host,
        int turn,
        bool deployWhenReady,
        long reviewedWorldlinesBeforeSearch,
        PotionRewardOutlook potionRewardOutlook = default,
        BattleDamageSnapshot? battleDamage = null)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _presentation = SolverOverlayPresentation.Searching;
        _waitingForNextTurnPlan = false;
        SolverController.InvalidateRenderedRouteAdoptionSeed();
        _lastSnapshot = null;
        _preliminarySnapshot = null;
        _searchBestSnapshot = null;
        _searchPotionRewardOutlook = potionRewardOutlook;
        _searchBattleDamage = battleDamage;
        _lastMessageText = null;
        _lastSearchingTurn = turn;
        _lastSearchDeployWhenReady = deployWhenReady;
        _lastReviewedWorldlinesBeforeSearch = reviewedWorldlinesBeforeSearch;
        _lastSearchProgressRatio = 0d;
        _reportedSearchElapsedSeconds = 0d;
        _shownSearchElapsedSeconds = 0d;
        _searchRequestBudgetSeconds = 0d;
        _shownSearchProgressRatio = 0d;
        _reviewedWorldlinesTarget = reviewedWorldlinesBeforeSearch;
        _shownReviewedWorldlines = reviewedWorldlinesBeforeSearch;
        _targetWorldlinesPerSecond = 0d;
        _shownWorldlinesPerSecond = 0d;
        _lastProgressReviewedWorldlines = 0L;
        _lastProgressElapsedMilliseconds = 0L;
        EnsureCreated(host);
        SetCurrentBossHpStrategyHint();
        _deployQueued = deployWhenReady;
        SetStatus(SolverText.Get("后台计算中"), Accent);
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("求解器当前考虑（尚未验证）");
        SetReviewText(null);
        SetSearchCardMode(searching: true);
        RenderSearchHeadline();
        RenderSearchElapsed();
        RenderSearchDetail(SolverText.Format($"第 {turn} 回合"), null, deployWhenReady);
        if (_searchProgressBar != null)
        {
            _searchProgressBar.Visible = true;
            _searchProgressBar.MaxValue = SolverSearchProfile.Default.MaxExpandedNodes;
            _searchProgressBar.Value = 0;
        }
        SetRouteVisibility(true);
        if (_strategyOutcomeRow != null)
        {
            foreach (Node child in _strategyOutcomeRow.GetChildren())
            {
                _strategyOutcomeRow.RemoveChild(child);
                child.QueueFree();
            }
            _strategyOutcomeRow.Visible = false;
        }
        if (_usedPotionOutcomeLabel != null)
        {
            string? usedPotionText = battleDamage is { } observedDamage
                ? SolverOverlaySnapshot.UsedPotionOutcome(observedDamage)
                : null;
            _usedPotionOutcomeLabel.Text = usedPotionText ?? string.Empty;
            _usedPotionOutcomeLabel.Visible = usedPotionText != null;
        }
        if (_potionOutcomeLabel != null)
            _potionOutcomeLabel.Visible = false;
        ShowSearchPotionReward();
        if (_hpOutcomeLabel != null)
            _hpOutcomeLabel.Visible = false;
        if (_stolenResourceOutcomeLabel != null)
            _stolenResourceOutcomeLabel.Visible = false;
        if (_hpRecoveredOutcomeLabel != null)
            _hpRecoveredOutcomeLabel.Visible = false;
        if (_deathOutcomeLabel != null)
            _deathOutcomeLabel.Visible = false;
        SolverRouteRow firstRow = EnsureRouteRow(0);
        firstRow.Visible = true;
        firstRow.TurnLabel.Text = SolverText.Format($"第 {turn} 回合");
        firstRow.ShowStatus(SolverText.Get("等待当前回合候选…"));
        firstRow.SetOutcome(string.Empty, TextMuted);
        for (int index = 1; index < SolverWeights.UiTurnRows; index++)
            SetRouteRowVisible(index, false);
        if (_routeScroll != null)
            _routeScroll.ScrollVertical = 0;
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_detailsPanel != null)
            _detailsPanel.Visible = false;
        SetDetailsButtonVisible(false);
        SetDetailsVisible(false);
        ShowLayer();
        RefreshControls();
        Entry.Logger.Info($"[CombatSolver/Test] UI_STATE state=searching turn={turn} deploy_queued={deployWhenReady}");
    }

    private static void ShowSearchPotionReward()
    {
        if (_rewardOutcomeLabel == null)
            return;
        string? reward = SolverOverlaySnapshot.RewardOutcome(_searchPotionRewardOutlook);
        _rewardOutcomeLabel.Visible = reward != null;
        _rewardOutcomeLabel.Text = reward ?? string.Empty;
    }

    public static void ShowPreliminaryResult(Node host, SolverOverlaySnapshot snapshot)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _presentation = SolverOverlayPresentation.Searching;
        _waitingForNextTurnPlan = false;
        _preliminarySnapshot = snapshot;
        _lastSnapshot = null;
        _searchBestSnapshot = snapshot;
        _lastMessageText = null;
        EnsureCreated(host);
        _deployQueued = false;
        Color statusColor = snapshot.StatusTone == SolverOverlayTone.Danger ? Danger : Accent;
        SetSearchCardMode(searching: false);
        SetStatus(
            SolverText.Get("深化中…"),
            statusColor,
            SolverText.Format($"第 {snapshot.StartTurnNumber} 回合"));
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverUiTokens.AdaptRichTextToActiveTheme(snapshot.SummaryText)
                + (snapshot.Turns.Count > SolverWeights.UiTurnRows
                    ? "\n" + SolverText.Format($"另有 {snapshot.Turns.Count - SolverWeights.UiTurnRows} 回合未展开显示")
                    : string.Empty);
        }
        SetReviewText(SolverText.Get("已找到可打路线，后台正在深化更优解…"));
        SetCurrentBossHpStrategyHint();
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = true;
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("推荐路线（深化中…）");
        PopulateRoute(snapshot, resetScroll: true);
        SetDetailsButtonVisible(false);
        SetDetailsVisible(false);
        ShowLayer();
        RefreshControls();
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_STATE state=preliminary turn={snapshot.StartTurnNumber} " +
            $"risk={snapshot.HasRisk} only_death_routes={snapshot.OnlyDeathRoutesFound}");
    }

    public static void ClearPreliminaryRefiningIndicator()
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (_preliminarySnapshot is not { } preliminary)
            return;
        _preliminarySnapshot = null;
        _presentation = SolverOverlayPresentation.Ready;
        SetSearchCardMode(searching: false);
        SetStatus(
            SolverText.Get("初步路线"),
            TextMuted,
            SolverText.Format($"第 {preliminary.StartTurnNumber} 回合"));
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("初步路线（已停止深化）");
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = false;
        SetReviewText(SolverText.Get("检测到手动操作，已停止后台深化"));
    }

    public static void ShowResult(Node host, SolverOverlaySnapshot snapshot)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _presentation = SolverOverlayPresentation.Ready;
        _waitingForNextTurnPlan = false;
        _preliminarySnapshot = null;
        _lastSnapshot = snapshot;
        _searchBestSnapshot = null;
        _searchPotionRewardOutlook = default;
        _searchBattleDamage = null;
        _lastMessageText = null;
        EnsureCreated(host);
        _deployQueued = false;
        Color statusColor = snapshot.StatusTone switch
        {
            SolverOverlayTone.Danger => Danger,
            SolverOverlayTone.Success => Success,
            _ => Accent,
        };
        SetSearchCardMode(searching: false);
        SetStatus(
            snapshot.StatusText,
            statusColor,
            snapshot.StatusContextText ?? SolverText.Format($"第 {snapshot.StartTurnNumber} 回合"));
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverUiTokens.AdaptRichTextToActiveTheme(snapshot.SummaryText)
                + (snapshot.Turns.Count > SolverWeights.UiTurnRows
                    ? "\n" + SolverText.Format($"另有 {snapshot.Turns.Count - SolverWeights.UiTurnRows} 回合未展开显示")
                    : string.Empty);
        }
        SetReviewText(snapshot.ReviewSummaryText);
        bool hasRouteDetails = !string.IsNullOrEmpty(snapshot.DetailsText);
        SetCurrentBossHpStrategyHint();
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = false;

        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("推荐路线");
        PopulateRoute(snapshot, resetScroll: true);
        SetDetailsButtonVisible(hasRouteDetails);
        if (_detailsText != null)
            _detailsText.Text = SolverUiTokens.AdaptRichTextToActiveTheme(snapshot.DetailsText);
        SetDetailsVisible(false);
        ShowLayer();
        RefreshControls();
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_STATE state=ready turn={snapshot.StartTurnNumber} " +
            $"risk={snapshot.HasRisk} only_death_routes={snapshot.OnlyDeathRoutesFound}");
    }

    private static void PopulateRoute(SolverOverlaySnapshot snapshot, bool resetScroll)
    {
        SetRouteVisibility(true);
        if (_strategyOutcomeRow != null)
        {
            foreach (Node child in _strategyOutcomeRow.GetChildren())
            {
                _strategyOutcomeRow.RemoveChild(child);
                child.QueueFree();
            }
            foreach (var outcome in snapshot.StrategyOutcomes)
            {
                Label label = CreateTextLabel(outcome.Text, 16, outcome.Satisfied ? Success : Warning, FontType.Bold);
                label.TooltipText = outcome.Text;
                label.HorizontalAlignment = HorizontalAlignment.Right;
                _strategyOutcomeRow.AddChild(label);
            }
            _strategyOutcomeRow.Visible = snapshot.StrategyOutcomes.Count > 0;
        }
        if (_stolenResourceOutcomeLabel != null)
        {
            _stolenResourceOutcomeLabel.Text = snapshot.UnrecoveredLootText ?? string.Empty;
            _stolenResourceOutcomeLabel.Visible = snapshot.UnrecoveredLootText != null;
        }
        if (_potionOutcomeLabel != null)
        {
            _potionOutcomeLabel.Visible = snapshot.PlannedPotionOutcomeText != null
                || snapshot.ProjectedBattlePotionCount > 0 && snapshot.UsedPotionOutcomeText == null;
            _potionOutcomeLabel.Text = snapshot.PlannedPotionOutcomeText
                ?? SolverText.Format($"预计用{snapshot.ProjectedBattlePotionCount}瓶药");
        }
        if (_rewardOutcomeLabel != null)
        {
            _rewardOutcomeLabel.Visible = snapshot.RewardOutcomeText != null;
            _rewardOutcomeLabel.Text = snapshot.RewardOutcomeText ?? string.Empty;
        }
        if (_usedPotionOutcomeLabel != null)
        {
            _usedPotionOutcomeLabel.Visible = snapshot.UsedPotionOutcomeText != null;
            _usedPotionOutcomeLabel.Text = snapshot.UsedPotionOutcomeText ?? string.Empty;
        }
        if (_hpOutcomeLabel != null)
            _hpOutcomeLabel.Visible = true;
        if (_hpRecoveredOutcomeLabel != null)
        {
            // Post-combat relic healing is reported next to route healing rather than folded into it:
            // it lands after the last action, so attributing it to a turn would misplace it.
            _hpRecoveredOutcomeLabel.Visible = snapshot.RouteHpRecovered > 0
                || snapshot.RoutePostCombatRelicHeal > 0;
            _hpRecoveredOutcomeLabel.Text =
                (snapshot.RouteHpRecovered, snapshot.RoutePostCombatRelicHeal) switch
                {
                    (> 0, > 0) => SolverText.Format($"路线回血  {snapshot.RouteHpRecovered} HP")
                        + SolverText.Format($"　战后遗物  {snapshot.RoutePostCombatRelicHeal} HP"),
                    (> 0, _) => SolverText.Format($"路线回血  {snapshot.RouteHpRecovered} HP"),
                    (_, > 0) => SolverText.Format($"战后遗物回血  {snapshot.RoutePostCombatRelicHeal} HP"),
                    _ => string.Empty,
                };
        }
        if (_deathOutcomeLabel != null)
            _deathOutcomeLabel.Visible = snapshot.OnlyDeathRoutesFound;
        for (int index = 0; index < SolverWeights.UiTurnRows; index++)
        {
            if (index >= snapshot.Turns.Count)
            {
                SetRouteRowVisible(index, false);
                continue;
            }
            SolverRouteRow row = EnsureRouteRow(index);
            row.Visible = true;
            SolverOverlayTurnSnapshot turn = snapshot.Turns[index];
            row.TurnLabel.Text = SolverText.Format($"第 {turn.Turn} 回合");
            row.Populate(turn);
            if (index == 0 && snapshot.PendingTurnSetup)
                row.SetTurnStartChoiceDeploymentState(active: true, completed: false);
            (string outcome, Color outcomeColor) = FormatTurnOutcome(turn);
            row.SetOutcome(
                outcome,
                outcomeColor,
                energyText: SolverText.Format($"余 {turn.EnergyLeft} 费"),
                enemyDamageText: turn.EnemyHpDamageLost is { } damage
                    ? SolverText.Format($"对敌伤害 {damage}")
                    : string.Empty);
        }
        if (resetScroll && _routeScroll != null)
            _routeScroll.ScrollVertical = 0;

        if (_hpOutcomeLabel != null)
        {
            _hpOutcomeLabel.Text = snapshot.HpOutcomeText;
            _hpOutcomeLabel.AddThemeColorOverride(
                "font_color",
                !snapshot.ProjectedBattleHpLossKnown
                    ? TextMuted
                    : snapshot.ProjectedBattleHpLost > 0
                        ? Danger
                        : Success);
        }
    }

    internal static (string Text, Color Color) FormatTurnOutcome(SolverOverlayTurnSnapshot turn)
    {
        // Damage alone reads wrong on a turn that also heals: the player wants the number the
        // turn actually leaves them at, not the hits they took on the way there.
        int netHpChange = turn.HpRecovered - turn.HpLoss;
        if (turn.CombatEnded)
        {
            string text = netHpChange != 0
                ? SolverText.Format($"战斗结束（{HpChangeText.Signed(netHpChange)} HP）")
                : SolverText.Get("战斗结束");
            Color color = netHpChange < 0 ? Danger : Success;
            return (text, color);
        }

        string turnText = netHpChange != 0
            ? $"{HpChangeText.Signed(netHpChange)} HP"
            : "0 HP";
        Color turnColor = netHpChange < 0 ? Danger : netHpChange > 0 ? Success : TextMuted;
        return (turnText, turnColor);
    }

    public static void ShowDeploying(Node host, int turn, int actionCount)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _presentation = SolverOverlayPresentation.Deploying;
        _waitingForNextTurnPlan = false;
        _lastDeploymentTurn = turn;
        _lastDeploymentActionCount = actionCount;
        _lastDeploymentEndedTurn = false;
        EnsureCreated(host);
        _deployQueued = false;
        SetSearchCardMode(searching: false);
        string statusContext = _lastSnapshot?.StartTurnNumber == turn
            && !string.IsNullOrEmpty(_lastSnapshot.StatusContextText)
                ? _lastSnapshot.StatusContextText
                : SolverText.Format($"第 {turn} 回合");
        SetStatus(SolverText.Get("正在执行"), Warning, statusContext);
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("正在执行的路线");
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]按推荐顺序执行 [b]{actionCount}[/b] 张牌，完成后结束本回合。[/color]");
        }
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = false;
        ShowDeploymentStep(turn, 0, actionCount, null);
        if (_routeScroll != null)
            _routeScroll.ScrollVertical = 0;
        ShowLayer();
        RefreshControls();
        Entry.Logger.Info($"[CombatSolver/Test] UI_STATE state=deploying turn={turn} card_count={actionCount}");
    }

    public static void ShowDeploymentStep(int turn, int completedActions, int actionCount, string? currentCardTitle)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (_presentation != SolverOverlayPresentation.Deploying || _lastDeploymentTurn != turn
            || _lastSnapshot?.StartTurnNumber != turn)
            return;
        if (RouteRows[0] == null)
            return;
        if (RouteRows[0].DeploymentActionCount != actionCount)
        {
            throw new InvalidOperationException(
                $"部署动作数为 {actionCount}，Overlay 动作胶囊数为 {RouteRows[0].DeploymentActionCount}。");
        }
        int? activeActionIndex = currentCardTitle != null && completedActions < actionCount
            ? completedActions
            : null;
        RouteRows[0].SetDeploymentProgress(completedActions, activeActionIndex);
        if (_summaryText != null && completedActions < actionCount && currentCardTitle != null)
        {
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]正在执行 [b]{completedActions + 1}/{actionCount}[/b]：[/color][color={SolverUiTokens.Palette.WarningHex}] {currentCardTitle}[/color]");
        }
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_DEPLOYMENT_STEP completed={completedActions} " +
            $"action_count={actionCount} active_action_index={activeActionIndex?.ToString() ?? "-"}");
    }

    public static void ShowEndTurnDeploymentStep()
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (RouteRows[0] == null)
            return;
        RouteRows[0].SetEndTurnDeploymentState(active: true, completed: false);
        if (_summaryText != null)
        {
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]正在执行：[/color]") +
                SolverText.Format($"[color={SolverUiTokens.Palette.WarningHex}] 结束回合[/color]");
        }
        Entry.Logger.Info("[CombatSolver/Test] UI_DEPLOYMENT_END_TURN state=active");
    }

    public static void ShowDeploymentComplete(Node host, int turn, int actionCount, bool endedTurn)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        if (_presentation != SolverOverlayPresentation.Deploying || _lastDeploymentTurn != turn
            || _lastSnapshot?.StartTurnNumber != turn)
        {
            Entry.Logger.Info($"[CombatSolver/Test] UI_DEPLOYMENT_COMPLETION turn={turn} current_turn={_lastSnapshot?.StartTurnNumber} presentation={_presentation}");
            return;
        }
        ShowDeploymentStep(turn, actionCount, actionCount, null);
        _presentation = SolverOverlayPresentation.ExecutedHistory;
        _waitingForNextTurnPlan = false;
        _lastDeploymentTurn = turn;
        _lastDeploymentActionCount = actionCount;
        _lastDeploymentEndedTurn = endedTurn;
        EnsureCreated(host);
        RouteRows[0].SetEndTurnDeploymentState(active: false, completed: endedTurn);
        _deployQueued = false;
        SetSearchCardMode(searching: false);
        string statusContext = _lastSnapshot?.StartTurnNumber == turn
            && !string.IsNullOrEmpty(_lastSnapshot.StatusContextText)
                ? _lastSnapshot.StatusContextText
                : SolverText.Format($"第 {turn} 回合");
        SetStatus(SolverText.Get("执行完成"), Accent, statusContext);
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("已执行路线（后续回合待校验）");
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = endedTurn
                ? SolverText.Format($"已按推荐路线打出 [b]{actionCount}[/b] 张牌，并提交结束回合动作。")
                : SolverText.Format($"已打出 [b]{actionCount}[/b] 张牌；战斗或当前回合已在执行期间结束。");
        }
        ShowLayer();
        RefreshControls();
        Entry.Logger.Info($"[CombatSolver/Test] UI_STATE state=deployment_complete turn={turn} card_count={actionCount} end_turn={endedTurn}");
    }

    public static void ShowWaitingForNextTurnPlan(Node host)
    {
        if (Entry.IsLiveAutoPilotMode)
        {
            _initializationPending = false;
            return;
        }
        _presentation = SolverOverlayPresentation.ExecutedHistory;
        _waitingForNextTurnPlan = true;
        if (_lastSnapshot == null)
        {
            Show(host, SolverText.Get("[b]战斗路线求解器[/b]\n等待下一回合方案。"));
            return;
        }

        EnsureCreated(host);
        SetSearchCardMode(searching: false);
        SetStatus(SolverText.Get("等待下一回合方案"), TextMuted, SolverText.Format($"第 {_lastDeploymentTurn} 回合已执行"));
        if (_routeHeadingLabel != null)
            _routeHeadingLabel.Text = SolverText.Get("已执行路线（后续回合待校验）");
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.TextSecondaryHex}]当前路线已经执行；等待下一回合方案就绪。[/color]");
        }
        ShowLayer();
        RefreshControls();
    }

    public static void ShowFullAutoStoppedAtCombatEnd(int turn)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SetStatus(SolverText.Get("方案就绪"), Success, SolverText.Format($"第 {turn} 回合    全自动已暂停"));
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverText.Format($"[color={SolverUiTokens.Palette.SuccessHex}]当前方案预计结束战斗，操作权已交还。[/color]");
        }
    }

    public static void ShowFullAutoStoppedAtRetainCardChoice(int turn, string cardTitle)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SetStatus(SolverText.Get("已暂停执行"), Accent, SolverText.Format($"第 {turn} 回合    等待手动选牌"));
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverText.Format(
                $"[color={SolverUiTokens.Palette.AccentHex}]检测到“{cardTitle}”的选牌流程，自动执行已暂停；请完成本次选牌后继续。[/color]");
        }
    }

    public static void ShowFullAutoStoppedAtDeathTurn(int turn)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SetStatus(SolverText.Get("已暂停执行"), Danger, SolverText.Format($"第 {turn} 回合    预计死亡"));
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}]当前方案预计本回合死亡，操作权已交还。[/color]");
        }
    }

    public static void ShowFullAutoStoppedAfterWorseRecalculation(
        int turn,
        int? previousProjectedBattleHpLost,
        int projectedBattleHpLost)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SetStatus(SolverText.Get("已暂停执行"), Danger, SolverText.Format($"第 {turn} 回合    重算后战损上升"));
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}]完整路线原预计 {previousProjectedBattleHpLost} HP，") +
                SolverText.Format($"重算后为 {projectedBattleHpLost} HP；全自动已暂停。[/color]\n") +
                (SolverController.AllowsPlayerUploadGuidance ? SolverUiTokens.BugReportUploadInstructionRichText : string.Empty);
        }
    }

    public static void ShowFullAutoStoppedAtLiveRisk(
        int turn,
        int plannedHpLoss,
        int liveHpLoss,
        bool playerDead)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SetStatus(
            SolverText.Get("已暂停执行"),
            Danger,
            playerDead
                ? SolverText.Format($"第 {turn} 回合    实机复核将死亡")
                : SolverText.Format($"第 {turn} 回合    实机复核战损上升"));
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text =
                SolverText.Format($"[color={SolverUiTokens.Palette.DangerHex}]路线预计掉血 {plannedHpLoss} HP，") +
                SolverText.Format($"结束回合前实机复核为 {liveHpLoss} HP；全自动未提交结束回合。[/color]\n") +
                (SolverController.AllowsPlayerUploadGuidance ? SolverUiTokens.BugReportUploadInstructionRichText : string.Empty);
        }
    }

    public static void RefreshControls()
    {
        if (Entry.IsLiveAutoPilotMode) return;
        if (_recalculateButton == null || _stopSearchButton == null || _adoptRouteButton == null
            || _freezeRouteButton == null
            || _executeButton == null || _fullAutoButton == null)
            return;

        RefreshFeedbackBanner();
        RefreshWorldlineBanner();
        RefreshGuidanceHints();

        bool solverDisabled = SolverController.SolverDisabled;
        if (_solverEnabledButton != null)
            _solverEnabledButton.Text = SolverText.Get(solverDisabled ? "求解器：关" : "求解器：开");
        bool searching = SolverController.IsSearching;
        bool adoptingRoute = SolverController.IsAdoptingCurrentRoute;
        bool canAdoptRoute = SolverController.CanAdoptCurrentRoute;
        bool canApplyCurrentTurn = SolverController.CanApplyCurrentTurn;
        bool canExecuteCurrentTurn = SolverController.CanExecuteCurrentTurn;
        bool canResumeRetainCardPause = SolverController.HasRetainCardPauseResume;
        if (!SolverController.ShouldAutomaticallySearchNextTurn
            && _lastSnapshot != null && _presentation == SolverOverlayPresentation.Ready)
        {
            SetStatus(
                SolverText.Get(canExecuteCurrentTurn ? "路线已保留" : "历史路线（仅供参考）"),
                canExecuteCurrentTurn ? Accent : TextMuted,
                _lastSnapshot.StatusContextText ?? SolverText.Format($"第 {_lastSnapshot.StartTurnNumber} 回合"));
            if (_routeHeadingLabel != null)
                _routeHeadingLabel.Text = SolverText.Get(canExecuteCurrentTurn
                    ? "已保存路线" : "已保存路线（已过期）");
        }
        _recalculateButton.Text = !SolverController.AutomaticCalculationEnabled
            && !SolverController.HasCalculatedThisCombat
                ? SolverText.Get("开始计算")
                : SolverText.Get("重新计算");
        _recalculateButton.Disabled = solverDisabled || searching
            || SolverController.IsDeploying || adoptingRoute;
        _stopSearchButton.Disabled = solverDisabled || !searching || SolverController.IsStoppingSearch;
        _adoptRouteButton.Disabled = solverDisabled || !canAdoptRoute || adoptingRoute;
        _adoptRouteButton.Text = adoptingRoute ? SolverText.Get("正在采用…") : SolverText.Get("采用当前路线");
        _freezeRouteButton.Text = SolverText.Get(SolverController.RouteFrozen ? "解除冻结" : "冻结路线");
        _freezeRouteButton.Disabled = solverDisabled || searching || SolverController.IsDeploying
            || adoptingRoute || !SolverController.HasRetainedRoute;
        _freezeRouteButton.TooltipText = SolverText.Get(SolverController.RouteFrozen
            ? "解除冻结；自动计算开启时，可从当前状态重新计算。"
            : "保留本场路线，暂停自动重算和全自动；失配路线仅供参考。");
        bool adoptingWonCandidate = searching && _searchBestSnapshot?.CandidateWon == true;
        SolverButtonStyle adoptRouteStyle = adoptingWonCandidate
            ? SolverButtonStyle.Primary
            : SolverButtonStyle.Secondary;
        if (_renderedAdoptRouteButtonStyle != adoptRouteStyle)
        {
            SolverUiTokens.ApplyButtonStyle(_adoptRouteButton, adoptRouteStyle);
            _renderedAdoptRouteButtonStyle = adoptRouteStyle;
        }
        _adoptRouteButton.TooltipText = SolverText.Get(searching && canAdoptRoute && !adoptingWonCandidate
            ? "尚未算出完胜，将采用当前最优生存推演；已开启的全自动或排队执行仍按原设置继续。"
            : "结束搜索并采用屏幕当前路线；已开启的全自动或排队执行仍按原设置继续。");
        _executeButton.Disabled = solverDisabled
            || SolverController.IsDeploying
            || SolverController.IsApplyingCurrentTurn
            || adoptingRoute
            || searching && !canApplyCurrentTurn
            || !searching && !canExecuteCurrentTurn && !canResumeRetainCardPause;
        if (SolverController.IsDeploying)
            _executeButton.Text = SolverText.Get("执行中…");
        else if (SolverController.IsApplyingCurrentTurn)
            _executeButton.Text = SolverText.Get("正在应用…");
        else if (searching)
            _executeButton.Text = SolverText.Get("应用当前回合");
        else if (_deployQueued)
            _executeButton.Text = SolverText.Get("已排队执行");
        else if (_presentation == SolverOverlayPresentation.ExecutedHistory
                 && !canExecuteCurrentTurn)
            _executeButton.Text = SolverText.Get("等待下一回合");
        else
            _executeButton.Text = SolverText.Get("执行本回合");
        SolverButtonStyle executeStyle = SolverButtonStyle.Secondary;
        if (_renderedExecuteButtonStyle != executeStyle)
        {
            SolverUiTokens.ApplyButtonStyle(_executeButton, executeStyle);
            _renderedExecuteButtonStyle = executeStyle;
        }

        _fullAutoButton.Text = SolverText.Get(SolverController.FullAutoEnabled ? "全自动：开" : "全自动：关");
        SolverUiTokens.ApplyButtonStyle(_fullAutoButton, SolverController.FullAutoEnabled ? SolverButtonStyle.Positive : SolverButtonStyle.Secondary);
        _fullAutoButton.Disabled = solverDisabled || adoptingRoute;
        if (_autoEnableFullAutoSwitch != null)
            _autoEnableFullAutoSwitch.ButtonPressed = SolverSettings.Current.AutoEnableFullAuto;
        _actionBar?.Refresh(new SolverActionBarState(_collapsed, searching,
            canAdoptRoute || adoptingRoute, SolverController.HasRetainedRoute || SolverController.RouteFrozen));
        _executeButton.TooltipText = SolverText.Get(solverDisabled ? "求解器已关闭，请从标题栏开启。"
            : adoptingRoute ? "正在采用路线，请等待完成。"
            : SolverController.IsDeploying ? "正在执行当前回合。"
            : _executeButton.Disabled ? "当前没有可执行的回合，请等待计算或完成当前选牌。"
            : "执行当前回合的动作。");

        CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
        bool combatActive = combat != null && CombatManager.Instance.IsInProgress;
        if (_growthStrategyButton != null)
        {
            _growthStrategyButton.Disabled = !combatActive;
            _growthStrategyButton.AddThemeColorOverride("font_color", _growthStrategyVisible ? Accent : SolverUiTokens.Palette.TextSecondary);
        }
        if (_growthStrategyVisible)
            _growthStrategyPanel?.Refresh(SolverController.IsDeploying);
        if (_relicStrategyButton != null)
        {
            _relicStrategyButton.Disabled = !combatActive;
            _relicStrategyButton.AddThemeColorOverride("font_color", _relicStrategyVisible ? Accent : SolverUiTokens.Palette.TextSecondary);
        }
        if (_relicStrategyVisible) _relicStrategyPanel?.Refresh(SolverController.IsDeploying);
        if (_potionStrategyButton != null)
        {
            _potionStrategyButton.Disabled = !combatActive;
            _potionStrategyButton.AddThemeColorOverride(
                "font_color",
                _potionStrategyVisible || SolverUiTokens.IsLightTheme
                    ? Accent
                    : SolverUiTokens.Palette.TextSecondary);
        }
        if (_potionStrategyVisible)
        {
            _potionStrategyPanel?.Refresh(
                combatActive ? combat : null,
                SolverController.IsDeploying);
        }
        bool showTheftPolicy = combat != null
            && combatActive
            && TheftEncounterStrategy.IsApplicable(combat);
        if (_theftPolicyControls != null)
            _theftPolicyControls.Visible = showTheftPolicy;
        if (!showTheftPolicy || _preserveResourcesButton == null || _letEscapeButton == null)
        {
            _renderedTheftPolicy = null;
            return;
        }

        SolverTheftPolicy activePolicy = SolverController.TheftPolicy
            ?? SolverTheftPolicy.PreserveResources;
        _preserveResourcesButton.Disabled = solverDisabled || SolverController.IsDeploying;
        _letEscapeButton.Disabled = solverDisabled || SolverController.IsDeploying;
        if (_renderedTheftPolicy != activePolicy)
        {
            SolverUiTokens.ApplyButtonStyle(
                _preserveResourcesButton,
                activePolicy == SolverTheftPolicy.PreserveResources
                    ? SolverButtonStyle.Positive
                    : SolverButtonStyle.Secondary);
            SolverUiTokens.ApplyButtonStyle(
                _letEscapeButton,
                activePolicy == SolverTheftPolicy.LetEscape
                    ? SolverButtonStyle.Primary
                    : SolverButtonStyle.Secondary);
            _renderedTheftPolicy = activePolicy;
        }
    }

    public static void Hide()
    {
        if (Entry.IsLiveAutoPilotMode) return;
        _ = CommitPendingGrowthStrategy();
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
            _layer.Visible = false;
    }

    public static void ApplyOverlayOpacity()
    {
        if (Entry.IsLiveAutoPilotMode) return;
        if (_panel == null || !GodotObject.IsInstanceValid(_panel))
            return;
        float opacity = Math.Clamp(SolverSettings.Current.OverlayOpacity, 0.25f, 1f);
        Color modulate = new(1f, 1f, 1f, opacity);
        _panel.Modulate = modulate;
        if (_rightResizeHandle != null)
            _rightResizeHandle.Modulate = modulate;
        if (_bottomResizeHandle != null)
            _bottomResizeHandle.Modulate = modulate;
        if (_cornerResizeHandle != null)
            _cornerResizeHandle.Modulate = modulate;
        if (_potionStrategyPanel != null)
            _potionStrategyPanel.Modulate = Colors.White;
        if (_growthStrategyPanel != null)
            _growthStrategyPanel.Modulate = Colors.White;
        if (_relicStrategyPanel != null) _relicStrategyPanel.Modulate = Colors.White;
    }

    public static void ApplyConfiguredTheme()
    {
        if (Entry.IsLiveAutoPilotMode) return;
        if (_themeRefreshQueued)
            return;
        _themeRefreshQueued = true;
        Callable.From(RebuildConfiguredTheme).CallDeferred();
    }

    private static void RebuildConfiguredTheme()
    {
        _themeRefreshQueued = false;
        SolverUiTokens.ConfigureTheme(SolverSettings.Current.OverlayTheme);
        if (_layer == null || !GodotObject.IsInstanceValid(_layer))
            return;
        _ = CommitPendingGrowthStrategy();
        Node host = _layer.GetParent()
            ?? throw new InvalidOperationException("CombatSolver overlay has no host node.");
        bool wasVisible = _layer.Visible;
        bool wasSettingsVisible = _settingsVisible;
        bool wasPotionStrategyVisible = _potionStrategyVisible;
        bool wasGrowthStrategyVisible = _growthStrategyVisible;
        bool wasRelicStrategyVisible = _relicStrategyVisible;
        bool wasCollapsed = _collapsed;
        bool wereDetailsVisible = _detailsVisible;
        SolverOverlayPresentation presentation = _presentation;
        bool wasWaitingForNextTurnPlan = _waitingForNextTurnPlan;
        bool hadPostCombatBar = _postCombatWorldlineLayer != null
            && GodotObject.IsInstanceValid(_postCombatWorldlineLayer)
            && _postCombatWorldlineLayer.Visible
            && WorldlineBannerState.PostCombatWitness != null;
        DisposePostCombatWorldlineLayer();
        CanvasLayer oldLayer = _layer;
        oldLayer.Visible = false;
        oldLayer.QueueFree();
        if (_viewport != null && GodotObject.IsInstanceValid(_viewport))
            _viewport.SizeChanged -= ApplyResponsiveLayout;
        _layer = null;
        _panel = null;
        _primaryColumn = null;
        _routesContainer = null;
        _settingsPanel = null;
        _potionStrategyPanel = null;
        _growthStrategyPanel = null;
        _relicStrategyPanel = null;
        Array.Clear(RouteRows);
        _viewport = null;
        _searchHeadlineLabel = null;
        _statisticsRow = null;
        _searchDetailText = null;
        _detailsSlot = null;
        _rightResizeHandle = null;
        _bottomResizeHandle = null;
        _cornerResizeHandle = null;
        _resizing = false;
        _layoutQueued = false;
        _remainingLayoutPasses = 0;
        _deferredLayout = default;
        _layoutPendingNextFrame = false;
        _renderedExecuteButtonStyle = null;
        _renderedAdoptRouteButtonStyle = null;
        _renderedTheftPolicy = null;
        _feedbackBanner = null;
        _feedbackBannerLabel = null;
        _feedbackUploadButton = null;
        _renderedFeedbackUploadButtonStyle = null;
        _worldlineBanner = null;
        _worldlineBannerLabel = null;
        _worldlineUploadButton = null;
        _renderedWorldlineUploadButtonStyle = null;
        _feedbackUploadInProgress = false;
        _feedbackUploadDialogOpen = false;

        if (_lastSnapshot is { } snapshot)
        {
            ShowResult(host, snapshot);
            if (presentation == SolverOverlayPresentation.Deploying)
                ShowDeploying(host, _lastDeploymentTurn, _lastDeploymentActionCount);
            else if (presentation == SolverOverlayPresentation.ExecutedHistory)
            {
                ShowDeploymentComplete(
                    host,
                    _lastDeploymentTurn,
                    _lastDeploymentActionCount,
                    _lastDeploymentEndedTurn);
                if (wasWaitingForNextTurnPlan)
                    ShowWaitingForNextTurnPlan(host);
            }
            if (SolverController.AutomaticSearchPaused)
                ShowSearchStopped(host);
        }
        else if (SolverController.SolverDisabled)
        {
            ShowDisabled(host);
        }
        else if (SolverController.AutomaticSearchPaused)
        {
            ShowSearchStopped(host);
        }
        else if (SolverController.IsSearching)
        {
            if (_preliminarySnapshot is { } preliminary)
            {
                ShowPreliminaryResult(host, preliminary);
            }
            else
            {
                ShowSearching(
                    host,
                    _lastSearchingTurn,
                    _lastSearchDeployWhenReady,
                    _lastReviewedWorldlinesBeforeSearch,
                    _searchPotionRewardOutlook,
                    _searchBattleDamage);
            }
        }
        else if (!SolverController.AutomaticCalculationEnabled)
        {
            ShowManualCalculationReady(host, SolverController.HasCalculatedThisCombat);
        }
        else
        {
            Show(host, _lastMessageText ?? SolverText.Get("界面主题已应用。"));
        }

        _settingsVisible = wasSettingsVisible;
        _potionStrategyVisible = wasPotionStrategyVisible;
        _growthStrategyVisible = wasGrowthStrategyVisible;
        _relicStrategyVisible = wasRelicStrategyVisible;
        if (wasSettingsVisible)
            EnsureSettingsPanel()?.Reload();
        if (wasPotionStrategyVisible)
            EnsurePotionStrategyPanel();
        if (wasGrowthStrategyVisible)
            EnsureGrowthStrategyPanel();
        if (wasRelicStrategyVisible)
            EnsureRelicStrategyPanel();
        if (wasPotionStrategyVisible || wasGrowthStrategyVisible || wasRelicStrategyVisible)
            RefreshControls();
        SetCollapsed(wasSettingsVisible ? false : wasCollapsed);
        if (!wasSettingsVisible && !wasCollapsed && wereDetailsVisible && _lastSnapshot != null)
            SetDetailsVisible(true);
        ApplyContentVisibility();
        ApplyOverlayOpacity();
        if (!wasVisible)
            Hide();
        if (hadPostCombatBar && WorldlineBannerState.PostCombatWitness is not null)
        {
            EnsurePostCombatWorldlineBarCreated(host);
            RefreshPostCombatWorldlineBanner();
            ApplyPostCombatWorldlineLayout();
            if (_postCombatWorldlineLayer != null && GodotObject.IsInstanceValid(_postCombatWorldlineLayer))
                _postCombatWorldlineLayer.Visible = true;
        }
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_THEME_APPLIED theme={SolverSettings.Current.OverlayTheme} " +
            $"opacity={SolverSettings.Current.OverlayOpacity:0.##}");
    }

    private static void EnsureCreated(Node host)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
            return;
        Create(host);
    }

    private static void Create(Node host)
    {
        if (_inputBridge == null || !GodotObject.IsInstanceValid(_inputBridge))
        {
            _inputBridge = new SolverOverlayInputBridge { Name = "CombatSolverOverlayInput" };
            host.AddChild(_inputBridge);
        }
        CanvasLayer layer = new()
        {
            Name = LayerName,
            Layer = 120,
        };
        PanelContainer panel = new()
        {
            Name = "Panel",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            Background,
            Border,
            SolverUiTokens.Radius.Large,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Md,
            shadow: true));

        VBoxContainer root = new()
        {
            Name = "Layout",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        root.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        panel.AddChild(root);

        root.AddChild(CreateHeader());
        root.AddChild(CreateSpeedXWarning());
        root.AddChild(CreateBossHpStrategyHint());

        HBoxContainer contentColumns = new()
        {
            Name = "ContentColumns",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        contentColumns.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Md);
        root.AddChild(contentColumns);

        VBoxContainer primaryColumn = new()
        {
            Name = "PrimaryColumn",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        primaryColumn.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        contentColumns.AddChild(primaryColumn);
        _primaryColumn = primaryColumn;
        primaryColumn.AddChild(CreateFeedbackBanner());
        primaryColumn.AddChild(CreateWorldlineBanner());
        primaryColumn.AddChild(CreateDivider());

        VBoxContainer lowerStack = new()
        {
            Name = "ContentAndActions",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        lowerStack.AddThemeConstantOverride("separation", 0);
        primaryColumn.AddChild(lowerStack);
        _mainStack = lowerStack;

        // Defer constructing hidden settings and strategy sidebars until first opened so
        // Combat 1 Turn 1 never pays ~600 hidden Control/SpinBox/texture loads on the main thread.
        _settingsPanel = null;
        _potionStrategyPanel = null;
        _growthStrategyPanel = null;
        _relicStrategyPanel = null;

        _body = new VBoxContainer
        {
            Name = "Body",
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _body.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        lowerStack.AddChild(_body);

        _body.AddChild(CreateSummarySection());
        _routeOutcomePanel = CreateSectionPanel("RouteOutcomePanel");
        _routeHeadingRow = new HFlowContainer
        {
            Alignment = FlowContainer.AlignmentMode.End,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _routeHeadingRow.AddThemeConstantOverride("h_separation", SolverUiTokens.Spacing.Md);
        _routeHeadingRow.AddThemeConstantOverride("v_separation", SolverUiTokens.Spacing.Xs);
        _routeHeadingLabel = CreateTextLabel(
            SolverText.Get("推荐路线"),
            SolverUiTokens.Type.Body,
            TextPrimary,
            FontType.Bold);
        _routeHeadingLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _routeHeadingLabel.Visible = false;
        _routeHeadingRow.AddChild(_routeHeadingLabel);
        _deathOutcomeLabel = CreateTextLabel(
            SolverText.Get("未找到生还路线"),
            SolverUiTokens.Type.Body,
            Danger,
            FontType.Bold);
        _deathOutcomeLabel.Visible = false;
        _deathOutcomeLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _routeHeadingRow.AddChild(_deathOutcomeLabel);
        _rewardOutcomeLabel = CreateTextLabel(string.Empty, SolverUiTokens.Type.Body, Accent, FontType.Bold);
        _rewardOutcomeLabel.Visible = false;
        _rewardOutcomeLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _routeHeadingRow.AddChild(_rewardOutcomeLabel);
        _usedPotionOutcomeLabel = CreateTextLabel(string.Empty, SolverUiTokens.Type.Body, Warning, FontType.Bold);
        _usedPotionOutcomeLabel.Visible = false;
        _usedPotionOutcomeLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _routeHeadingRow.AddChild(_usedPotionOutcomeLabel);
        _potionOutcomeLabel = CreateTextLabel(SolverText.Get("预计用1瓶药"), SolverUiTokens.Type.Body, Warning, FontType.Bold);
        _potionOutcomeLabel.Visible = false;
        _potionOutcomeLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _potionOutcomeLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _routeHeadingRow.AddChild(_potionOutcomeLabel);
        _stolenResourceOutcomeLabel = CreateTextLabel(string.Empty, SolverUiTokens.Type.Body, Danger, FontType.Bold);
        _stolenResourceOutcomeLabel.Visible = false;
        _routeHeadingRow.AddChild(_stolenResourceOutcomeLabel);
        _strategyOutcomeRow = new HFlowContainer { Alignment = FlowContainer.AlignmentMode.End, Visible = false };
        _strategyOutcomeRow.AddThemeConstantOverride("h_separation", SolverUiTokens.Spacing.Md);
        _routeHeadingRow.AddChild(_strategyOutcomeRow);
        _hpOutcomeLabel = CreateTextLabel(SolverText.Get("本局扣血  0 HP"), SolverUiTokens.Type.Body, Success, FontType.Bold);
        _hpOutcomeLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _hpOutcomeLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _routeHeadingRow.AddChild(_hpOutcomeLabel);
        // Healing keeps its own label so it stays green while the loss label turns red.
        _hpRecoveredOutcomeLabel = CreateTextLabel(
            SolverText.Get("路线回血  0 HP"),
            SolverUiTokens.Type.Body,
            Success,
            FontType.Bold);
        _hpRecoveredOutcomeLabel.Visible = false;
        _hpRecoveredOutcomeLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _hpRecoveredOutcomeLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _routeHeadingRow.AddChild(_hpRecoveredOutcomeLabel);
        HBoxContainer routeSummary = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        routeSummary.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Md);
        routeSummary.AddChild(CreateTextLabel(SolverText.Get("当前路线摘要"), SolverUiTokens.Type.Body, TextPrimary, FontType.Bold));
        routeSummary.AddChild(_routeHeadingRow);
        _routeOutcomePanel.AddChild(routeSummary);
        _body.AddChild(_routeOutcomePanel);
        _body.MoveChild(_routeOutcomePanel, 0);
        VBoxContainer routes = new()
        {
            Name = "Routes",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        routes.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        _routesContainer = routes;
        Array.Clear(RouteRows);
        // Only pre-create row 0 for the initial searching display; additional rows materialize on demand.
        EnsureRouteRow(0);
        _routeScroll = new ScrollContainer
        {
            Name = "RouteScroll",
            CustomMinimumSize = new Vector2(0, SolverUiTokens.Size.RouteViewportHeight),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            // Reserve the vertical scrollbar slot even when hidden so crossing the vertical
            // overflow threshold never changes the route flow width or minimum width.
            VerticalScrollMode = ScrollContainer.ScrollMode.Reserve,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _routeScroll.AddChild(routes);
        _body.AddChild(_routeScroll);

        _detailsPanel = CreateSectionPanel("DetailsPanel");
        _detailsText = CreateRichText(SolverUiTokens.Type.Caption);
        _detailsText.FitContent = true;
        _detailsText.CustomMinimumSize = new Vector2(0, 56);
        _detailsPanel.AddChild(_detailsText);
        _detailsPanel.Visible = false;
        _body.AddChild(_detailsPanel);

        _footerDivider = CreateDivider();
        lowerStack.AddChild(_footerDivider);
        MarginContainer footerArea = new()
        {
            Name = "FooterArea",
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        footerArea.AddThemeConstantOverride("margin_top", SolverUiTokens.Spacing.Sm);
        footerArea.AddChild(CreateFooter());
        lowerStack.AddChild(footerArea);

        layer.AddChild(panel);
        _rightResizeHandle = CreateResizeHandle("RightResizeHandle", ResizeEdge.Right);
        _bottomResizeHandle = CreateResizeHandle("BottomResizeHandle", ResizeEdge.Bottom);
        _cornerResizeHandle = CreateResizeHandle("CornerResizeHandle", ResizeEdge.BottomRight);
        layer.AddChild(_rightResizeHandle);
        layer.AddChild(_bottomResizeHandle);
        layer.AddChild(_cornerResizeHandle);
        layer.AddChild(new SolverOverlayMotionDriver { Name = "CombatSolverOverlayMotion" });
        host.AddChild(layer);
        _layer = layer;
        _panel = panel;
        _deferredLayout = Callable.From(() => ApplyResponsiveLayoutDeferred(panel));
        ApplyOverlayOpacity();
        if (_viewport != null && GodotObject.IsInstanceValid(_viewport))
            _viewport.SizeChanged -= ApplyResponsiveLayout;
        _viewport = host.GetViewport();
        _viewport.SizeChanged += ApplyResponsiveLayout;
        panel.MinimumSizeChanged += QueueResponsiveLayout;
        _panelPosition = SolverSettings.OverlayPosition
            ?? new Vector2(SolverUiTokens.Size.PanelMargin, SolverUiTokens.Size.PanelMargin);
        _requestedPanelPosition = _panelPosition;
        _customPanelSize = SolverSettings.OverlaySize;
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_POSITION_LOADED persisted={SolverSettings.OverlayPosition.HasValue} " +
            $"x={_panelPosition.X:F1} y={_panelPosition.Y:F1} " +
            $"size_persisted={_customPanelSize.HasValue} " +
            $"w={_customPanelSize?.X.ToString("F1") ?? "-"} " +
            $"h={_customPanelSize?.Y.ToString("F1") ?? "-"}");
        _dragging = false;
        _resizing = false;
        _settingsVisible = false;
        _potionStrategyVisible = false;
        _growthStrategyVisible = false;
        _relicStrategyVisible = false;
        SetCollapsed(false);
        Entry.Logger.Info("[CombatSolver/Test] UI_CREATE responsive=true content_fit_height=true minimum_size_reflow=true draggable=true drag_coordinates=viewport drag_relayout=release_only resizable=right+bottom+corner resize_grip=three_diagonal_lines size_persisted=true route_scroll_expand=true max_width=viewport max_height=viewport route_row_height=44 route_viewport_height=148 visible_unwrapped_route_rows=3 cached_route_rows=16 all_searched_turns=true route_scroll=true persistent_status_card=true compact_title=true compact_footer=true collapsed_action_buttons=true footer_pause_toggles=false settings_pause_toggles=true footer_top_margin=8 details_in_status_row=true battle_hp_in_route_heading=true sold_hp_summary=false three_column_routes=true semantic_action_pills=true full_target_names=true whole_pill_kill_highlight=true text_outline_px=2 wrapped_summary=true summary_bold_metric=true flat_collapse=true plain_details_button=true full_auto_positive_toggle=true no_middle_dot=true status_badge=true plain_action_buttons=true always_show_energy=true plain_route_heading=true settings_button=true settings_persisted=true settings_tabs=general+performance+feedback notification_policy=three_state performance_controls=max_combat_solve_seconds+max_dop kill_pill=green_with_target_names status_badge=content_width deployment_speed_settings=true search_status=fixed_columns_seconds only_death_marker=true relic_action_labels=true position_persisted=true theft_policy_buttons=contextual stop_search_button=true memory_bar=false");
        Entry.Logger.Info("[CombatSolver/Test] UI_FEEDBACK_BANNER position=full_width manual_improvement=green unexpected_replan=red export_prompt=full_bug_report");
    }

    private static SolverRouteRow EnsureRouteRow(int index)
    {
        if (RouteRows[index] is { } existing && GodotObject.IsInstanceValid(existing))
            return existing;
        // Materialize sequentially so child indices inside _routesContainer always match 0..index.
        for (int i = 0; i <= index; i++)
        {
            if (RouteRows[i] is { } current && GodotObject.IsInstanceValid(current))
                continue;
            SolverRouteRow created = new(i);
            RouteRows[i] = created;
            _routesContainer?.AddChild(created);
        }
        return RouteRows[index]!;
    }

    private static SolverSettingsPanel? EnsureSettingsPanel()
    {
        if (_settingsPanel != null && GodotObject.IsInstanceValid(_settingsPanel))
            return _settingsPanel;
        if (_primaryColumn == null || !GodotObject.IsInstanceValid(_primaryColumn))
            return null;
        _settingsPanel = new SolverSettingsPanel
        {
            Visible = false,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        _settingsPanel.ResetPositionRequested += ResetOverlayPosition;
        _settingsPanel.PotionRewardPredictionChanged += OnPotionRewardPredictionChanged;
        _settingsPanel.BugReportUploadStateChanged += OnBugReportUploadStateChanged;
        _primaryColumn.AddChild(_settingsPanel);
        return _settingsPanel;
    }

    private static SolverPotionStrategyPanel? EnsurePotionStrategyPanel()
    {
        if (_potionStrategyPanel != null && GodotObject.IsInstanceValid(_potionStrategyPanel))
            return _potionStrategyPanel;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer))
            return null;
        _potionStrategyPanel = new SolverPotionStrategyPanel();
        _potionStrategyPanel.CloseRequested += TogglePotionStrategy;
        _potionStrategyPanel.DirectiveChanged += OnPotionDirectiveChanged;
        _potionStrategyPanel.PresetRequested += OnPotionPresetRequested;
        _layer.AddChild(_potionStrategyPanel);
        _potionStrategyPanel.Modulate = Colors.White;
        return _potionStrategyPanel;
    }

    private static SolverGrowthStrategyPanel? EnsureGrowthStrategyPanel()
    {
        if (_growthStrategyPanel != null && GodotObject.IsInstanceValid(_growthStrategyPanel))
            return _growthStrategyPanel;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer))
            return null;
        _growthStrategyPanel = new SolverGrowthStrategyPanel();
        _growthStrategyPanel.CloseRequested += ToggleGrowthStrategy;
        _growthStrategyPanel.PolicyChanged += OnGrowthPolicyChanged;
        _growthStrategyPanel.BrightestFlameLimitChanged += OnBrightestFlameLimitChanged;
        _growthStrategyPanel.RetainCardRandomnessRulesChanged += OnRetainCardRandomnessRulesChanged;
        _growthStrategyPanel.IgnoreLongTermRewardsChanged += OnIgnoreLongTermRewardsChanged;
        _layer.AddChild(_growthStrategyPanel);
        _growthStrategyPanel.Modulate = Colors.White;
        return _growthStrategyPanel;
    }

    private static SolverRelicStrategyPanel? EnsureRelicStrategyPanel()
    {
        if (_relicStrategyPanel != null && GodotObject.IsInstanceValid(_relicStrategyPanel))
            return _relicStrategyPanel;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer))
            return null;
        _relicStrategyPanel = new SolverRelicStrategyPanel();
        _relicStrategyPanel.CloseRequested += ToggleRelicStrategy;
        _relicStrategyPanel.PolicyChanged += OnRelicPolicyChanged;
        _layer.AddChild(_relicStrategyPanel);
        _relicStrategyPanel.Modulate = Colors.White;
        return _relicStrategyPanel;
    }

    private static Control CreateHeader()
    {
        HBoxContainer header = new()
        {
            Name = "Header",
            CustomMinimumSize = new Vector2(0, 32),
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Move,
        };
        header.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        header.GuiInput += OnHeaderGuiInput;

        Label title = CreateTextLabel(SolverText.Get("战斗路线求解器"), SolverUiTokens.Type.Title, TextPrimary, FontType.Bold);
        title.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
        header.AddChild(title);

        _solverEnabledButton = CreateHeaderButton(SolverText.Get("求解器：开"), 90);
        _solverEnabledButton.Pressed += () => SolverController.SetSolverDisabled(!SolverController.SolverDisabled);
        header.AddChild(_solverEnabledButton);

        Control spacer = new()
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        header.AddChild(spacer);

        _potionStrategyButton = CreateHeaderButton(SolverText.Get("药水"), 48);
        _potionStrategyButton.Pressed += TogglePotionStrategy;
        header.AddChild(_potionStrategyButton);
        _growthStrategyButton = CreateHeaderButton(SolverText.Get("成长"), 48);
        _growthStrategyButton.Pressed += ToggleGrowthStrategy;
        header.AddChild(_growthStrategyButton);
        _relicStrategyButton = CreateHeaderButton(SolverText.Get("遗物"), 48);
        _relicStrategyButton.Pressed += ToggleRelicStrategy;
        header.AddChild(_relicStrategyButton);

        _settingsButton = CreateHeaderButton(SolverText.Get("设置"), 54);
        _settingsButton.Pressed += ToggleSettings;
        header.AddChild(_settingsButton);

        _collapseButton = CreateHeaderButton(SolverText.Get("−  收起"), 54);
        _collapseButton.Pressed += ToggleCollapsed;
        _collapseButton.TooltipText = SolverText.Get("收起路线内容；Ctrl＋F9 显示或隐藏整个求解器界面。");
        header.AddChild(_collapseButton);

        return header;
    }

    private static Control CreateResizeHandle(string name, ResizeEdge edge)
    {
        Control handle = edge == ResizeEdge.BottomRight
            ? new TextureRect
            {
                Texture = SolverUiTokens.CreateResizeGripTexture(
                    new Color(SolverUiTokens.Palette.TextMuted, 0.88f)),
                StretchMode = TextureRect.StretchModeEnum.KeepCentered,
            }
            : new Control();
        handle.Name = name;
        handle.MouseFilter = Control.MouseFilterEnum.Stop;
        handle.ZIndex = 1;
        handle.MouseDefaultCursorShape = edge switch
        {
            ResizeEdge.Right => Control.CursorShape.Hsize,
            ResizeEdge.Bottom => Control.CursorShape.Vsize,
            _ => Control.CursorShape.Fdiagsize,
        };
        handle.GuiInput += inputEvent => OnResizeHandleGuiInput(inputEvent, edge);
        return handle;
    }

    private static Control CreateFeedbackBanner()
    {
        _feedbackBanner = new PanelContainer
        {
            Name = "FeedbackBanner",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        HBoxContainer row = new()
        {
            Name = "FeedbackBannerRow",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);

        _feedbackBannerLabel = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            Success,
            FontType.Bold);
        _feedbackBannerLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _feedbackBannerLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _feedbackBannerLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(_feedbackBannerLabel);

        _feedbackUploadButton = SolverUiTokens.CreateButton(
            SolverText.Get("一键提交"),
            SolverButtonStyle.Primary);
        _feedbackUploadButton.Name = "FeedbackQuickSubmitButton";
        _feedbackUploadButton.Visible = false;
        _feedbackUploadButton.CustomMinimumSize = new Vector2(0, 30);
        _feedbackUploadButton.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _feedbackUploadButton.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _feedbackUploadButton.Pressed += OnFeedbackQuickSubmitPressed;
        _renderedFeedbackUploadButtonStyle = SolverButtonStyle.Primary;
        row.AddChild(_feedbackUploadButton);

        _feedbackBanner.AddChild(row);
        return _feedbackBanner;
    }

    private static Control CreateWorldlineBanner()
    {
        _worldlineBanner = new PanelContainer
        {
            Name = "WorldlineBanner",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _worldlineBanner.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.WorldlineBannerBackground,
            SolverUiTokens.Palette.WorldlineBannerBorder,
            SolverUiTokens.Radius.Small,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Sm));
        HBoxContainer row = new()
        {
            Name = "WorldlineBannerRow",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);

        _worldlineBannerLabel = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            SolverUiTokens.Palette.WorldlineGold,
            FontType.Bold);
        _worldlineBannerLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _worldlineBannerLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _worldlineBannerLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(_worldlineBannerLabel);

        _worldlineUploadButton = SolverUiTokens.CreateButton(
            SolverText.Get("一键提交"),
            SolverButtonStyle.Highlight);
        _worldlineUploadButton.Name = "WorldlineQuickSubmitButton";
        _worldlineUploadButton.Visible = false;
        _worldlineUploadButton.CustomMinimumSize = new Vector2(0, 30);
        _worldlineUploadButton.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _worldlineUploadButton.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _worldlineUploadButton.Pressed += OnWorldlineQuickSubmitPressed;
        _renderedWorldlineUploadButtonStyle = SolverButtonStyle.Highlight;
        row.AddChild(_worldlineUploadButton);

        _worldlineBanner.AddChild(row);
        SolverLocaleRefresh.Bind(_worldlineBanner, RefreshWorldlineBanner);
        return _worldlineBanner;
    }

    private static Button CreateHeaderButton(string text, float minimumWidth)
    {
        Button button = SolverUiTokens.CreateButton(text, SolverButtonStyle.Secondary);
        button.CustomMinimumSize = new Vector2(minimumWidth, SolverUiTokens.Size.ButtonHeight);
        button.ApplyLocaleFontSubstitution(FontType.Bold, "font");
        return button;
    }

    private static Control CreateSpeedXWarning()
    {
        _speedXWarningButton = CreateDismissibleGuidanceHint(
            "SpeedXWarning",
            DismissSpeedXWarning);
        return _speedXWarningButton;
    }

    private static Button CreateDismissibleGuidanceHint(
        string name,
        Action dismiss)
    {
        Button button = SolverUiTokens.CreateButton(string.Empty, SolverButtonStyle.Secondary);
        button.Name = name;
        button.Visible = false;
        button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        button.CustomMinimumSize = new Vector2(0, 44);
        button.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        button.AddThemeStyleboxOverride("normal", CreateNoticeBox());
        button.AddThemeStyleboxOverride("hover", CreateNoticeBox(hover: true));
        button.Pressed += dismiss;
        return button;
    }

    private static StyleBoxFlat CreateNoticeBox(bool hover = false)
        => SolverUiTokens.CreateBox(
            hover ? SolverUiTokens.Palette.SurfaceHover : SolverUiTokens.Palette.SurfaceRaised,
            hover ? SolverUiTokens.Palette.Border : SolverUiTokens.Palette.BorderSubtle,
            SolverUiTokens.Radius.Small,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Xxs);

    private static Control CreateBossHpStrategyHint()
    {
        _bossHpStrategyHintButton = SolverUiTokens.CreateButton(
            string.Empty,
            SolverButtonStyle.Secondary);
        _bossHpStrategyHintButton.Name = "BossHpStrategyHint";
        _bossHpStrategyHintButton.Visible = false;
        _bossHpStrategyHintButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _bossHpStrategyHintButton.CustomMinimumSize = new Vector2(0, 44);
        _bossHpStrategyHintButton.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _bossHpStrategyHintButton.AddThemeStyleboxOverride("normal", CreateNoticeBox());
        _bossHpStrategyHintButton.AddThemeStyleboxOverride("hover", CreateNoticeBox(hover: true));
        _bossHpStrategyHintButton.Pressed += DismissBossHpStrategyHint;
        return _bossHpStrategyHintButton;
    }

    private static Control CreateSummarySection()
    {
        _summaryPanel = CreateSectionPanel("SummaryPanel");
        _summaryPanel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            Surface,
            SolverUiTokens.Palette.BorderSubtle,
            SolverUiTokens.Radius.Medium,
            horizontalPadding: SolverUiTokens.Spacing.Md,
            verticalPadding: SolverUiTokens.Spacing.Sm));
        _summaryPanel.MouseFilter = Control.MouseFilterEnum.Pass;
        _summaryPanel.CustomMinimumSize = Vector2.Zero;

        VBoxContainer layout = new() { MouseFilter = Control.MouseFilterEnum.Pass };
        layout.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);

        // Row 1: Status pill + high-contrast primary headline/summary + right-aligned elapsed or Details button.
        HBoxContainer statusRow = new()
        {
            Name = "StatusRow",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        statusRow.AddThemeConstantOverride("separation", 10);

        _summaryStatusBadge = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(0, 24),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
        };
        _summaryStateLabel = CreateTextLabel(
            SolverText.Get("等待战斗状态"),
            SolverUiTokens.Type.Caption,
            TextMuted,
            FontType.Bold);
        _summaryStatusBadge.AddChild(_summaryStateLabel);
        statusRow.AddChild(_summaryStatusBadge);

        _searchHeadlineLabel = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Metric,
            TextPrimary,
            FontType.Bold);
        _searchHeadlineLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _searchHeadlineLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _searchHeadlineLabel.CustomMinimumSize = new Vector2(0, 22);
        _searchHeadlineLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _searchHeadlineLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _searchHeadlineLabel.Visible = false;
        statusRow.AddChild(_searchHeadlineLabel);

        _summaryText = CreateRichText(SolverUiTokens.Type.Metric);
        _summaryText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _summaryText.FitContent = true;
        _summaryText.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _summaryText.CustomMinimumSize = new Vector2(0, 22);
        _summaryText.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _summaryText.ApplyLocaleFontSubstitution(FontType.Bold, "normal_font");
        statusRow.AddChild(_summaryText);

        _progressText = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            SolverUiTokens.Palette.TextSecondary,
            FontType.Bold);
        _progressText.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _progressText.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _progressText.HorizontalAlignment = HorizontalAlignment.Right;
        _progressText.CustomMinimumSize = new Vector2(0, 22);
        _progressText.AutowrapMode = TextServer.AutowrapMode.Off;
        _progressText.Visible = false;
        statusRow.AddChild(_progressText);

        _detailsButton = new SolverDetailsButton
        {
            Visible = false,
        };
        _detailsButton.Pressed += ToggleDetails;
        _detailsSlot = new MarginContainer
        {
            CustomMinimumSize = new Vector2(0, 24),
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            Visible = false,
        };
        _detailsSlot.AddChild(_detailsButton);
        statusRow.AddChild(_detailsSlot);
        layout.AddChild(statusRow);

        // Row 2: Live search phase + candidate summary while searching, or turn context + high-contrast worldline count.
        _statisticsRow = new HBoxContainer
        {
            Name = "StatisticsRow",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 20),
            Visible = false,
        };
        _statisticsRow.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Md);

        _searchDetailText = CreateRichText(SolverUiTokens.Type.Body);
        _searchDetailText.AddThemeColorOverride("default_color", SolverUiTokens.Palette.TextSecondary);
        _searchDetailText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _searchDetailText.FitContent = true;
        _searchDetailText.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _searchDetailText.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _searchDetailText.CustomMinimumSize = new Vector2(0, 20);
        _searchDetailText.ApplyLocaleFontSubstitution(FontType.Bold, "normal_font");
        _searchDetailText.Visible = false;
        _statisticsRow.AddChild(_searchDetailText);

        _summaryContextLabel = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            SolverUiTokens.Palette.TextSecondary,
            FontType.Bold);
        _summaryContextLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _summaryContextLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _summaryContextLabel.CustomMinimumSize = new Vector2(0, 20);
        _summaryContextLabel.AutowrapMode = TextServer.AutowrapMode.Off;
        _summaryContextLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _summaryContextLabel.Visible = false;
        _statisticsRow.AddChild(_summaryContextLabel);

        _reviewText = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            TextPrimary,
            FontType.Bold);
        _reviewText.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _reviewText.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _reviewText.HorizontalAlignment = HorizontalAlignment.Right;
        _reviewText.CustomMinimumSize = new Vector2(0, 20);
        _reviewText.AutowrapMode = TextServer.AutowrapMode.Off;
        _reviewText.Visible = false;
        _statisticsRow.AddChild(_reviewText);

        layout.AddChild(_statisticsRow);

        // Row 3: Smooth search progress bar with symmetric vertical spacing.
        _searchProgressBar = new ProgressBar
        {
            Name = "SearchProgress",
            MinValue = 0,
            MaxValue = SolverSearchProfile.Default.MaxExpandedNodes,
            // Range rounds to Step (0.01 by default); on the 0..1 ratio that is a 1% grid, about ten
            // pixels on a wide overlay, which turns the eased fill back into visible steps.
            Step = 0,
            Value = 0,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0, 4),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _searchProgressBar.AddThemeStyleboxOverride("background",
            SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.ProgressBackground,
                SolverUiTokens.Palette.BorderSubtle,
                SolverUiTokens.Radius.Small,
                0,
                0,
                borderWidth: 1));
        _searchProgressBar.AddThemeStyleboxOverride("fill",
            SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.ProgressFill,
                Colors.Transparent,
                SolverUiTokens.Radius.Small,
                0,
                0,
                borderWidth: 0));
        layout.AddChild(_searchProgressBar);
        _summaryPanel.AddChild(layout);
        return _summaryPanel;
    }

    private static Control CreateFooter()
    {
        _theftPolicyControls = new HBoxContainer
        {
            Name = "TheftPolicy",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _theftPolicyControls.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Xs);
        _preserveResourcesButton = CreateButton(SolverText.Get("保牌/保钱"), false);
        _preserveResourcesButton.CustomMinimumSize = new Vector2(112, SolverUiTokens.Size.ButtonHeight);
        _preserveResourcesButton.Pressed += () => OnTheftPolicyPressed(SolverTheftPolicy.PreserveResources);
        _theftPolicyControls.AddChild(_preserveResourcesButton);
        _letEscapeButton = CreateButton(SolverText.Get("放走"), false);
        _letEscapeButton.CustomMinimumSize = new Vector2(72, SolverUiTokens.Size.ButtonHeight);
        _letEscapeButton.Pressed += () => OnTheftPolicyPressed(SolverTheftPolicy.LetEscape);
        _theftPolicyControls.AddChild(_letEscapeButton);
        _body!.AddChild(_theftPolicyControls);
        _body.MoveChild(_theftPolicyControls, 2);

        _recalculateButton = CreateButton(SolverText.Get("重新计算"), false);
        _recalculateButton.CustomMinimumSize = new Vector2(112, SolverUiTokens.Size.ButtonHeight);
        _recalculateButton.Pressed += OnRecalculatePressed;

        _stopSearchButton = CreateButton(SolverText.Get("停止计算"), false);
        SolverUiTokens.ApplyButtonStyle(_stopSearchButton, SolverButtonStyle.Danger);
        _stopSearchButton.CustomMinimumSize = new Vector2(112, SolverUiTokens.Size.ButtonHeight);
        _stopSearchButton.Pressed += OnStopSearchPressed;

        _adoptRouteButton = CreateButton(SolverText.Get("采用当前路线"), false);
        _adoptRouteButton.CustomMinimumSize = new Vector2(132, SolverUiTokens.Size.ButtonHeight);
        _adoptRouteButton.Pressed += OnAdoptRoutePressed;
        _adoptRouteButton.TooltipText = SolverText.Get("结束搜索并采用屏幕当前路线；已开启的全自动或排队执行仍按原设置继续。");

        _freezeRouteButton = CreateButton(SolverText.Get("冻结路线"), false);
        _freezeRouteButton.CustomMinimumSize = new Vector2(112, SolverUiTokens.Size.ButtonHeight);
        _freezeRouteButton.Pressed += OnFreezeRoutePressed;

        _executeButton = CreateButton(SolverText.Get("执行本回合"), false);
        _renderedExecuteButtonStyle = SolverButtonStyle.Secondary;
        _executeButton.CustomMinimumSize = new Vector2(132, SolverUiTokens.Size.ButtonHeight);
        _executeButton.Pressed += OnExecutePressed;

        _fullAutoButton = SolverUiTokens.CreateButton(SolverText.Get("全自动：关"), SolverButtonStyle.Secondary);
        _fullAutoButton.CustomMinimumSize = new Vector2(144, SolverUiTokens.Size.ButtonHeight);
        _fullAutoButton.TooltipText = SolverText.Get("控制本场自动续打。关闭后，正在执行的动作按原流程完成。");
        _fullAutoButton.Pressed += OnFullAutoPressed;

        HBoxContainer autoStart = new()
        {
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            TooltipText = SolverText.Get("每场战斗开始时自动开启全自动。本场手动停止后保持停止，下场战斗再次开启。"),
        };
        autoStart.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        autoStart.AddChild(CreateTextLabel(SolverText.Get("自动开启全自动"), SolverUiTokens.Type.Body, TextPrimary, FontType.Bold));
        _autoEnableFullAutoSwitch = SolverSettingsPanel.CreateToggle();
        _autoEnableFullAutoSwitch.CustomMinimumSize = new Vector2(38, 20);
        _autoEnableFullAutoSwitch.TooltipText = autoStart.TooltipText;
        _autoEnableFullAutoSwitch.ButtonPressed = SolverSettings.Current.AutoEnableFullAuto;
        _autoEnableFullAutoSwitch.Toggled += enabled =>
        {
            if (SolverSettings.Current.AutoEnableFullAuto != enabled)
                SolverSettings.Update(SolverSettings.Current with { AutoEnableFullAuto = enabled });
        };
        autoStart.AddChild(_autoEnableFullAutoSwitch);

        _actionBar = new SolverActionBar(_executeButton, _recalculateButton, _stopSearchButton,
            _adoptRouteButton, _freezeRouteButton, _fullAutoButton, autoStart);
        return _actionBar;
    }

    private static PanelContainer CreateSectionPanel(string name)
    {
        PanelContainer panel = new()
        {
            Name = name,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            Surface,
            SolverUiTokens.Palette.BorderSubtle,
            SolverUiTokens.Radius.Medium,
            SolverUiTokens.Spacing.Sm,
            SolverUiTokens.Spacing.Sm));
        return panel;
    }

    private static Label CreateTextLabel(
        string text,
        int size,
        Color color,
        FontType fontType = FontType.Bold)
    {
        return SolverUiTokens.CreateLabel(text, size, color, fontType);
    }

    private static RichTextLabel CreateRichText(int size)
    {
        return SolverUiTokens.CreateRichText(size);
    }

    private static Button CreateButton(string text, bool primary)
    {
        return SolverUiTokens.CreateButton(text, primary ? SolverButtonStyle.Primary : SolverButtonStyle.Secondary);
    }

    private static ColorRect CreateDivider() => new()
    {
        Color = SolverUiTokens.Palette.BorderSubtle,
        CustomMinimumSize = new Vector2(0, 1),
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };

    private static void SetStatus(string text, Color color, string context = "")
    {
        if (_summaryStateLabel == null)
            return;
        _summaryStateLabel.Text = text;
        _summaryStateLabel.AddThemeColorOverride("font_color", color);
        if (_summaryStatusBadge != null)
        {
            _summaryStatusBadge.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.SurfaceRaised,
                SolverUiTokens.Palette.BorderSubtle,
                SolverUiTokens.Radius.Small,
                horizontalPadding: SolverUiTokens.Spacing.Sm,
                verticalPadding: 2));
        }
        if (_summaryContextLabel != null)
            _summaryContextLabel.Text = context;
        RefreshStatisticsRowVisibility();
    }

    private static void SetSearchCardMode(bool searching)
    {
        if (_searchHeadlineLabel != null)
            _searchHeadlineLabel.Visible = searching;
        if (_summaryText != null)
            _summaryText.Visible = !searching;
        if (_progressText != null)
            _progressText.Visible = searching;
        if (_searchDetailText != null)
            _searchDetailText.Visible = searching;
        if (searching)
            SetDetailsButtonVisible(false);
        RefreshStatisticsRowVisibility();
    }

    private static void SetDetailsButtonVisible(bool visible)
    {
        if (_detailsButton != null)
            _detailsButton.Visible = visible;
        if (_detailsSlot != null)
            _detailsSlot.Visible = visible;
    }

    private static void RefreshStatisticsRowVisibility()
    {
        if (_statisticsRow == null)
            return;
        bool searching = _searchDetailText != null && _searchDetailText.Visible;
        bool hasContext = !searching && _summaryContextLabel != null && !string.IsNullOrEmpty(_summaryContextLabel.Text);
        bool hasReview = !searching && _reviewText != null && _reviewText.Visible;
        _statisticsRow.Visible = searching || hasContext || hasReview;
        if (_summaryContextLabel != null)
            _summaryContextLabel.Visible = !searching && (hasContext || hasReview);
        if (searching && _reviewText != null)
            _reviewText.Visible = false;
    }

    private static void SetMessageContent(string text)
    {
        SetSearchCardMode(searching: false);
        if (_summaryPanel != null)
            _summaryPanel.Visible = true;
        if (_summaryText != null)
        {
            _summaryText.Visible = true;
            _summaryText.Text = SolverUiTokens.AdaptRichTextToActiveTheme(text);
        }
        if (_searchProgressBar != null)
            _searchProgressBar.Visible = false;
        SetRouteVisibility(false);
        if (_detailsPanel != null)
            _detailsPanel.Visible = false;
        SetDetailsButtonVisible(false);
        SetDetailsVisible(false);
    }

    private static void OnFeedbackQuickSubmitPressed()
    {
        if (_feedbackUploadInProgress || _feedbackUploadDialogOpen
            || _feedbackUploadOutcome == FeedbackUploadOutcome.Succeeded)
        {
            return;
        }
        if (EnsureSettingsPanel()?.TriggerUploadDialogFromBanner() == true)
            Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=feedback_quick_submit_dialog");
    }

    private static void OnWorldlineQuickSubmitPressed()
    {
        if (_feedbackUploadInProgress || _feedbackUploadDialogOpen
            || _worldlineUploadOutcome == FeedbackUploadOutcome.Succeeded
            || WorldlineBannerState.IsSubmitted(CombatBugReportExporter.SelectedWorldline))
        {
            return;
        }
        if (EnsureSettingsPanel()?.TriggerUploadDialogFromBanner() == true)
            Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=worldline_quick_submit_dialog");
    }

    private static void OnPostCombatQuickSubmitPressed()
    {
        if (_feedbackUploadInProgress || _feedbackUploadDialogOpen
            || _worldlineUploadOutcome == FeedbackUploadOutcome.Succeeded
            || WorldlineBannerState.IsSubmitted(CombatBugReportExporter.SelectedWorldline))
        {
            return;
        }
        if ((_primaryColumn == null || !GodotObject.IsInstanceValid(_primaryColumn))
            && NGame.Instance is { } host)
        {
            EnsureCreated(host);
            if (_layer != null && GodotObject.IsInstanceValid(_layer))
                _layer.Visible = false;
        }
        if (EnsureSettingsPanel()?.TriggerUploadDialogFromBanner() == true)
            Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=post_combat_worldline_quick_submit_dialog");
    }

    private static void OnPostCombatWorldlineDismissed()
    {
        WorldlineBannerState.DismissPostCombat();
        HidePostCombatWorldlineLayer();
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=post_combat_worldline_dismissed");
    }

    private static void OnBugReportUploadStateChanged(BugReportUploadUiState state)
    {
        switch (state)
        {
            case BugReportUploadUiState.DialogOpen:
                _feedbackUploadDialogOpen = true;
                break;
            case BugReportUploadUiState.InProgress:
                _feedbackUploadDialogOpen = false;
                _feedbackUploadInProgress = true;
                break;
            case BugReportUploadUiState.Succeeded:
                _feedbackUploadDialogOpen = false;
                _feedbackUploadInProgress = false;
                if (_activeFeedbackPromptKey != null)
                    _feedbackUploadOutcome = FeedbackUploadOutcome.Succeeded;
                if (CombatBugReportExporter.SelectedWorldline is { } uploadedWorldline)
                {
                    WorldlineBannerState.MarkSubmitted(uploadedWorldline);
                    _worldlineUploadOutcome = FeedbackUploadOutcome.Succeeded;
                }
                break;
            case BugReportUploadUiState.Failed:
                _feedbackUploadDialogOpen = false;
                _feedbackUploadInProgress = false;
                if (_activeFeedbackPromptKey != null)
                    _feedbackUploadOutcome = FeedbackUploadOutcome.Failed;
                if (CombatBugReportExporter.SelectedWorldline != null)
                    _worldlineUploadOutcome = FeedbackUploadOutcome.Failed;
                break;
            case BugReportUploadUiState.Canceled:
                _feedbackUploadDialogOpen = false;
                _feedbackUploadInProgress = false;
                _feedbackUploadOutcome = FeedbackUploadOutcome.None;
                if (!WorldlineBannerState.IsSubmitted(CombatBugReportExporter.SelectedWorldline))
                    _worldlineUploadOutcome = FeedbackUploadOutcome.None;
                break;
            default:
                _feedbackUploadDialogOpen = false;
                break;
        }
        RefreshFeedbackBanner();
        RefreshWorldlineBanner();
        RefreshPostCombatWorldlineBanner();
    }

    private static void RefreshFeedbackBanner()
    {
        if (_feedbackBanner == null || _feedbackBannerLabel == null)
            return;

        string? text;
        Color tone;
        bool canQuickSubmit = false;
        string? promptKey = null;

        if (SolverController.AllowsPlayerUploadGuidance && SolverController.UnexpectedReplanCount > 0)
        {
            text = SolverText.Get("出现计划外重算，可能是模拟或算法问题。") +
                   SolverUiTokens.BugReportUploadInstruction;
            tone = Danger;
            canQuickSubmit = true;
            promptKey = $"replan:{SolverController.UnexpectedReplanCount}";
        }
        else if (SolverController.BugReportUploadRecommended)
        {
            text = SolverText.Get("求解器记录到需要反馈的异常。") +
                   SolverUiTokens.BugReportUploadInstruction;
            tone = Danger;
            canQuickSubmit = true;
            promptKey = "recommended";
        }
        else
        {
            text = null;
            tone = TextMuted;
        }

        if (OnlinePresence.AvailableUpdateVersion is { } latestVersion)
        {
            string notice = SolverText.Format($"求解器新版本 {latestVersion} 已发布，请更新 Mod 后重启游戏。");
            text = text == null ? notice : notice + "\n" + text;
            if (tone == TextMuted)
                tone = Warning;
        }

        if (!string.Equals(_activeFeedbackPromptKey, promptKey, StringComparison.Ordinal))
        {
            _activeFeedbackPromptKey = promptKey;
            if (!_feedbackUploadInProgress)
                _feedbackUploadOutcome = FeedbackUploadOutcome.None;
        }

        bool visibilityChanged = _feedbackBanner.Visible != (text != null);
        _feedbackBanner.Visible = text != null;
        if (text != null)
        {
            _feedbackBannerLabel.Text = text;
            _feedbackBannerLabel.AddThemeColorOverride("font_color", tone);
            _feedbackBanner.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.SurfaceRaised,
                SolverUiTokens.Palette.BorderSubtle,
                SolverUiTokens.Radius.Small,
                SolverUiTokens.Spacing.Md,
                SolverUiTokens.Spacing.Sm));
        }

        if (_feedbackUploadButton != null)
        {
            bool buttonVisible = text != null && canQuickSubmit;
            if (_feedbackUploadButton.Visible != buttonVisible)
                visibilityChanged = true;
            _feedbackUploadButton.Visible = buttonVisible;
            if (buttonVisible)
            {
                ApplyQuickSubmitButtonState(
                    _feedbackUploadButton,
                    _feedbackUploadOutcome,
                    isWorldlineBanner: false,
                    ref _renderedFeedbackUploadButtonStyle);
            }
        }

        if (visibilityChanged)
            QueueResponsiveLayout();
    }

    private static void RefreshWorldlineBanner()
    {
        if (_worldlineBanner == null || _worldlineBannerLabel == null
            || !GodotObject.IsInstanceValid(_worldlineBanner)
            || !GodotObject.IsInstanceValid(_worldlineBannerLabel))
        {
            return;
        }

        WorldlineWitness? witness = CombatBugReportExporter.CurrentWorldline;
        string? promptKey = witness == null ? null : $"worldline:{WorldlineBannerState.WitnessKey(witness)}";
        if (!string.Equals(_activeWorldlinePromptKey, promptKey, StringComparison.Ordinal))
        {
            _activeWorldlinePromptKey = promptKey;
            if (!_feedbackUploadInProgress)
            {
                _worldlineUploadOutcome = WorldlineBannerState.IsSubmitted(witness)
                    ? FeedbackUploadOutcome.Succeeded
                    : FeedbackUploadOutcome.None;
            }
        }

        bool visible = witness != null;
        bool visibilityChanged = _worldlineBanner.Visible != visible;
        _worldlineBanner.Visible = visible;
        if (witness != null)
        {
            _worldlineBannerLabel.Text = DescribeVerifiedWorldline(witness);
            _worldlineBannerLabel.AddThemeColorOverride("font_color", SolverUiTokens.Palette.WorldlineGold);
            _worldlineBanner.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.WorldlineBannerBackground,
                SolverUiTokens.Palette.WorldlineBannerBorder,
                SolverUiTokens.Radius.Small,
                SolverUiTokens.Spacing.Md,
                SolverUiTokens.Spacing.Sm));
        }

        if (_worldlineUploadButton != null && GodotObject.IsInstanceValid(_worldlineUploadButton))
        {
            if (_worldlineUploadButton.Visible != visible)
                visibilityChanged = true;
            _worldlineUploadButton.Visible = visible;
            if (visible)
            {
                FeedbackUploadOutcome outcome = WorldlineBannerState.IsSubmitted(witness)
                    ? FeedbackUploadOutcome.Succeeded
                    : _worldlineUploadOutcome;
                ApplyQuickSubmitButtonState(
                    _worldlineUploadButton,
                    outcome,
                    isWorldlineBanner: true,
                    ref _renderedWorldlineUploadButtonStyle);
            }
        }

        if (visibilityChanged)
            QueueResponsiveLayout();
    }

    internal static void PreservePostCombatWorldlineBanner(
        Node? host,
        WorldlineWitness witness,
        bool combatWon)
    {
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (!WorldlineBannerState.TryEnterPostCombat(witness, combatWon))
        {
            HidePostCombatWorldlineLayer();
            return;
        }
        if (host == null || !GodotObject.IsInstanceValid(host))
            return;
        EnsurePostCombatWorldlineBarCreated(host);
        RefreshPostCombatWorldlineBanner();
        ApplyPostCombatWorldlineLayout();
        if (_postCombatWorldlineLayer != null && GodotObject.IsInstanceValid(_postCombatWorldlineLayer))
            _postCombatWorldlineLayer.Visible = true;
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_POST_COMBAT_WORLDLINE_SHOWN kind={witness.Kind} " +
            $"rescue={witness.IsRescueVictory} hp={witness.Anchor.ProjectedBattleHpLost}->{witness.Candidate.ProjectedBattleHpLost}");
    }

    internal static void OnCombatStartingForWorldlineBanner()
    {
        WorldlineBannerState.OnCombatStarting();
        HidePostCombatWorldlineLayer();
    }

    internal static void ClearPostCombatWorldlineBanner()
    {
        WorldlineBannerState.ClearPostCombat();
        HidePostCombatWorldlineLayer();
    }

    private static void EnsurePostCombatWorldlineBarCreated(Node host)
    {
        if (_postCombatWorldlineLayer != null && GodotObject.IsInstanceValid(_postCombatWorldlineLayer)
            && _postCombatWorldlinePanel != null && GodotObject.IsInstanceValid(_postCombatWorldlinePanel))
        {
            return;
        }

        DisposePostCombatWorldlineLayer();
        CanvasLayer layer = new()
        {
            Name = "CombatSolverPostCombatWorldline",
            Layer = 121,
            Visible = false,
        };
        PanelContainer panel = new()
        {
            Name = "PostCombatWorldlineBar",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.WorldlineBannerBackground,
            SolverUiTokens.Palette.WorldlineBannerBorder,
            SolverUiTokens.Radius.Medium,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Sm,
            shadow: true));

        HBoxContainer row = new()
        {
            Name = "PostCombatWorldlineRow",
            MouseFilter = Control.MouseFilterEnum.Pass,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);

        Label label = CreateTextLabel(
            string.Empty,
            SolverUiTokens.Type.Body,
            SolverUiTokens.Palette.WorldlineGold,
            FontType.Bold);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        label.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(label);

        Button uploadButton = SolverUiTokens.CreateButton(
            SolverText.Get("一键提交"),
            SolverButtonStyle.Highlight);
        uploadButton.Name = "PostCombatWorldlineQuickSubmitButton";
        uploadButton.CustomMinimumSize = new Vector2(0, 30);
        uploadButton.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        uploadButton.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        uploadButton.Pressed += OnPostCombatQuickSubmitPressed;
        row.AddChild(uploadButton);

        Button closeButton = SolverUiTokens.CreateButton("×", SolverButtonStyle.Secondary);
        closeButton.Name = "PostCombatWorldlineCloseButton";
        closeButton.CustomMinimumSize = new Vector2(28, 30);
        closeButton.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        closeButton.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        closeButton.TooltipText = SolverText.Get("关闭提示");
        closeButton.Pressed += OnPostCombatWorldlineDismissed;
        row.AddChild(closeButton);

        panel.AddChild(row);
        layer.AddChild(panel);
        host.AddChild(layer);

        _postCombatWorldlineLayer = layer;
        _postCombatWorldlinePanel = panel;
        _postCombatWorldlineLabel = label;
        _postCombatWorldlineUploadButton = uploadButton;
        _postCombatWorldlineCloseButton = closeButton;
        _renderedPostCombatUploadButtonStyle = SolverButtonStyle.Highlight;

        _postCombatViewport = host.GetViewport();
        if (_postCombatViewport != null && GodotObject.IsInstanceValid(_postCombatViewport))
            _postCombatViewport.SizeChanged += ApplyPostCombatWorldlineLayout;
        panel.MinimumSizeChanged += QueuePostCombatWorldlineLayout;
        SolverLocaleRefresh.Bind(panel, RefreshPostCombatWorldlineBanner);
    }

    private static void RefreshPostCombatWorldlineBanner()
    {
        if (_postCombatWorldlineLayer == null || !GodotObject.IsInstanceValid(_postCombatWorldlineLayer)
            || _postCombatWorldlinePanel == null || !GodotObject.IsInstanceValid(_postCombatWorldlinePanel)
            || _postCombatWorldlineLabel == null || !GodotObject.IsInstanceValid(_postCombatWorldlineLabel))
        {
            return;
        }

        // _postCombatWitness is armed only after Reset("combat_ended") and cleared on combat start or overlay show;
        // do not gate on CombatManager.IsInProgress because CombatEndedEvent can fire before that flag flips false.
        WorldlineBannerView view = WorldlineBannerState.Evaluate(
            inCombat: false,
            hasAnomalyPrompt: false,
            currentWorldline: null,
            selectedWorldline: CombatBugReportExporter.SelectedWorldline);
        if (!view.ShowPostCombatWorldlineBar || view.ActiveWorldline is not { } witness)
        {
            _postCombatWorldlineLayer.Visible = false;
            return;
        }

        _postCombatWorldlineLabel.Text = DescribeVerifiedWorldline(witness);
        _postCombatWorldlineLabel.AddThemeColorOverride("font_color", SolverUiTokens.Palette.WorldlineGold);
        _postCombatWorldlinePanel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.WorldlineBannerBackground,
            SolverUiTokens.Palette.WorldlineBannerBorder,
            SolverUiTokens.Radius.Medium,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Sm,
            shadow: true));

        if (_postCombatWorldlineUploadButton != null && GodotObject.IsInstanceValid(_postCombatWorldlineUploadButton))
        {
            FeedbackUploadOutcome outcome = WorldlineBannerState.IsSubmitted(witness)
                ? FeedbackUploadOutcome.Succeeded
                : _worldlineUploadOutcome;
            ApplyQuickSubmitButtonState(
                _postCombatWorldlineUploadButton,
                outcome,
                isWorldlineBanner: true,
                ref _renderedPostCombatUploadButtonStyle);
        }
        if (_postCombatWorldlineCloseButton != null && GodotObject.IsInstanceValid(_postCombatWorldlineCloseButton))
            _postCombatWorldlineCloseButton.TooltipText = SolverText.Get("关闭提示");

        QueuePostCombatWorldlineLayout();
    }

    private static void QueuePostCombatWorldlineLayout()
        => Callable.From(ApplyPostCombatWorldlineLayout).CallDeferred();

    private static void ApplyPostCombatWorldlineLayout()
    {
        if (_postCombatWorldlinePanel == null || !GodotObject.IsInstanceValid(_postCombatWorldlinePanel)
            || _postCombatViewport == null || !GodotObject.IsInstanceValid(_postCombatViewport))
        {
            return;
        }
        Vector2 viewportSize = _postCombatViewport.GetVisibleRect().Size;
        const float margin = 16f;
        float availableWidth = Math.Max(0f, viewportSize.X - margin * 2f);
        float availableHeight = Math.Max(0f, viewportSize.Y - margin * 2f);
        Vector2 minSize = _postCombatWorldlinePanel.GetCombinedMinimumSize();
        float preferredWidth = Math.Clamp(viewportSize.X * 0.48f, 420f, 680f);
        float width = Math.Clamp(
            Math.Max(preferredWidth, minSize.X),
            Math.Min(minSize.X, availableWidth),
            availableWidth);
        float height = Math.Min(Math.Max(minSize.Y, 44f), availableHeight);
        float x = Math.Clamp(
            (viewportSize.X - width) * 0.5f,
            margin,
            Math.Max(margin, viewportSize.X - width - margin));
        // Anchor just below the top HUD bar so the central rewards panel and Proceed button stay unobstructed.
        float y = Math.Clamp(
            Math.Clamp(viewportSize.Y * 0.085f, 58f, 92f),
            margin,
            Math.Max(margin, viewportSize.Y - height - margin));
        _postCombatWorldlinePanel.OffsetLeft = x;
        _postCombatWorldlinePanel.OffsetTop = y;
        _postCombatWorldlinePanel.OffsetRight = x + width;
        _postCombatWorldlinePanel.OffsetBottom = y + height;
    }

    private static void HidePostCombatWorldlineLayer()
    {
        if (_postCombatWorldlineLayer != null && GodotObject.IsInstanceValid(_postCombatWorldlineLayer))
            _postCombatWorldlineLayer.Visible = false;
    }

    private static void DisposePostCombatWorldlineLayer()
    {
        if (_postCombatViewport != null && GodotObject.IsInstanceValid(_postCombatViewport))
            _postCombatViewport.SizeChanged -= ApplyPostCombatWorldlineLayout;
        if (_postCombatWorldlineLayer != null && GodotObject.IsInstanceValid(_postCombatWorldlineLayer))
        {
            _postCombatWorldlineLayer.Visible = false;
            _postCombatWorldlineLayer.QueueFree();
        }
        _postCombatWorldlineLayer = null;
        _postCombatWorldlinePanel = null;
        _postCombatWorldlineLabel = null;
        _postCombatWorldlineUploadButton = null;
        _postCombatWorldlineCloseButton = null;
        _renderedPostCombatUploadButtonStyle = null;
        _postCombatViewport = null;
    }

    private static void ApplyQuickSubmitButtonState(
        Button button,
        FeedbackUploadOutcome outcome,
        bool isWorldlineBanner,
        ref SolverButtonStyle? renderedStyle)
    {
        bool busy = _feedbackUploadInProgress || _feedbackUploadDialogOpen
            || _settingsPanel?.IsUploadBusy == true;
        string buttonText;
        bool disabled;
        SolverButtonStyle buttonStyle;
        if (_feedbackUploadInProgress)
        {
            buttonText = SolverText.Get("提交中…");
            disabled = true;
            buttonStyle = SolverButtonStyle.Secondary;
        }
        else if (outcome == FeedbackUploadOutcome.Succeeded)
        {
            buttonText = SolverText.Get("已提交");
            disabled = true;
            buttonStyle = SolverButtonStyle.Positive;
        }
        else if (outcome == FeedbackUploadOutcome.Failed)
        {
            buttonText = SolverText.Get("重试提交");
            disabled = busy;
            buttonStyle = isWorldlineBanner
                ? SolverButtonStyle.Highlight
                : SolverButtonStyle.Danger;
        }
        else
        {
            buttonText = SolverText.Get("一键提交");
            disabled = busy;
            buttonStyle = isWorldlineBanner
                ? SolverButtonStyle.Highlight
                : SolverButtonStyle.Primary;
        }

        button.Text = buttonText;
        button.Disabled = disabled;
        if (renderedStyle != buttonStyle)
        {
            SolverUiTokens.ApplyButtonStyle(button, buttonStyle);
            renderedStyle = buttonStyle;
        }
    }

    internal static string DescribeVerifiedWorldline(WorldlineWitness witness)
        => WorldlineBannerText.Describe(witness);

    internal static void RefreshGuidanceHints(bool? speedXPresentForTesting = null)
    {
        if (Entry.IsLiveAutoPilotMode) return;
        SolverSettingsData settings = SolverSettings.Current;
        SetGuidanceHint(
            _speedXWarningButton,
            settings.ShowSpeedXWarning
                && (speedXPresentForTesting ?? LoadedModWarnings.SpeedXPresent),
            SpeedXWarningText);
    }

    private static void SetGuidanceHint(Button? button, bool visible, string text)
    {
        if (button == null)
            return;
        string localized = SolverText.Get(text);
        bool changed = button.Visible != visible
            || !string.Equals(button.Text, localized, StringComparison.Ordinal);
        button.Text = localized;
        button.Visible = visible;
        if (changed)
            QueueResponsiveLayout();
    }

    private static void SetRouteVisibility(bool visible)
    {
        if (_routeHeadingRow != null)
            _routeHeadingRow.Visible = visible;
        if (_routeOutcomePanel != null)
            _routeOutcomePanel.Visible = visible;
        for (int index = 0; index < SolverWeights.UiTurnRows; index++)
            SetRouteRowVisible(index, visible);
        QueueResponsiveLayout();
    }

    private static void SetRouteRowVisible(int index, bool visible)
    {
        if (RouteRows[index] is { } row && GodotObject.IsInstanceValid(row))
            row.Visible = visible;
    }

    private static void ShowLayer()
    {
        // 呈现路径完成后消费初始化请求，并应用用户选择的可见性。
        _initializationPending = false;
        if (Entry.IsLiveAutoPilotMode)
            return;
        if (CombatManager.Instance.IsInProgress)
            ClearPostCombatWorldlineBanner();
        if (_layer != null)
            _layer.Visible = !_userHiddenFromShortcut;
    }

    internal static bool ToggleVisibilityFromShortcut()
    {
        if (Entry.IsLiveAutoPilotMode)
            return false;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (_layer == null
            || !GodotObject.IsInstanceValid(_layer)
            || !CombatManager.Instance.IsInProgress
            || state == null
            || state.Players.Count != 1
            || BugReportUploadDialog.IsOpen)
        {
            return false;
        }
        if (!_userHiddenFromShortcut)
            _ = CommitPendingGrowthStrategy();
        _userHiddenFromShortcut = !_userHiddenFromShortcut;
        _layer.Visible = !_userHiddenFromShortcut;
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=toggle_visibility visible={_layer.Visible}");
        return true;
    }

    private static void ToggleCollapsed()
    {
        SetCollapsed(!_collapsed);
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=collapse collapsed={_collapsed}");
    }

    private static void ToggleSettings()
    {
        _relicStrategyVisible = false;
        if (_settingsVisible && _settingsPanel?.CommitPending() == false)
            return;
        if (!CommitPendingGrowthStrategy())
            return;
        if (_collapsed)
            SetCollapsed(false);
        _settingsVisible = !_settingsVisible;
        if (_settingsVisible)
            _potionStrategyVisible = false;
        if (_settingsVisible)
            _growthStrategyVisible = false;
        if (_settingsVisible)
            EnsureSettingsPanel()?.Reload();
        ApplyContentVisibility();
        QueueResponsiveLayout();
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=settings visible={_settingsVisible}");
    }

    private static void TogglePotionStrategy()
    {
        _relicStrategyVisible = false;
        if (_settingsVisible && _settingsPanel?.CommitPending() == false)
            return;
        if (!CommitPendingGrowthStrategy())
            return;
        if (_collapsed)
            SetCollapsed(false);
        _settingsVisible = false;
        _potionStrategyVisible = !_potionStrategyVisible;
        _growthStrategyVisible = false;
        if (_potionStrategyVisible)
            EnsurePotionStrategyPanel()?.Invalidate();
        RefreshControls();
        ApplyContentVisibility();
        QueueResponsiveLayout();
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_ACTION action=potion_strategy visible={_potionStrategyVisible}");
    }

    private static void DismissSpeedXWarning()
    {
        SolverSettings.Update(SolverSettings.Current with
        {
            ShowSpeedXWarning = false,
        });
        RefreshGuidanceHints();
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=speedx_warning_dismissed");
    }

    private static void DismissBossHpStrategyHint()
    {
        SolverSettingsData data = SolverSettings.Current;
        SolverSettingsData updated = _activeBossHpRelief switch
        {
            BossHpRelief.ActClearHeal => data with
            {
                ShowActTransitionBossHpStrategyHint = false,
            },
            BossHpRelief.RunEnding => data with
            {
                ShowFinalBossHpStrategyHint = false,
            },
            _ => data,
        };
        if (!ReferenceEquals(updated, data))
            SolverSettings.Update(updated);
        RefreshBossHpStrategyHint();
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_ACTION action=boss_hp_strategy_hint_dismissed " +
            $"relief={_activeBossHpRelief}");
    }

    private static void SetCurrentBossHpStrategyHint()
    {
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        SetBossHpStrategyHint(
            state != null && CombatManager.Instance.IsInProgress
                ? ActEndingBossPolicy.ResolveHpRelief(state)
                : BossHpRelief.None);
    }

    private static void SetBossHpStrategyHint(BossHpRelief relief)
    {
        _activeBossHpRelief = relief;
        RefreshBossHpStrategyHint();
    }

    public static void RefreshBossHpStrategyHint()
    {
        if (Entry.IsLiveAutoPilotMode) return;
        if (_bossHpStrategyHintButton == null)
            return;
        SolverSettingsData settings = SolverSettings.Current;
        bool enabled = _activeBossHpRelief switch
        {
            BossHpRelief.ActClearHeal => settings.ShowActTransitionBossHpStrategyHint,
            BossHpRelief.RunEnding => settings.ShowFinalBossHpStrategyHint,
            _ => false,
        };
        bool visible = enabled && !_collapsed && !_settingsVisible;
        string text = _activeBossHpRelief switch
        {
            BossHpRelief.ActClearHeal when settings.ActTransitionBossHpStrategy
                == BossHpStrategy.MinimizeHpLoss
                => SolverText.Get("本场为第一、二幕的幕末 Boss 战。当前选择最低战损，不折算战后回复；可在 设置 > 常规 > 幕末 Boss 中切换，重新计算后生效。点击本消息后不再提示"),
            BossHpRelief.ActClearHeal
                => SolverText.Get("本场为第一、二幕的幕末 Boss 战。当前选择通关优先，按战后回复 80% 折算血量并优先保留药水；可在 设置 > 常规 > 幕末 Boss 中切换，重新计算后生效。点击本消息后不再提示"),
            BossHpRelief.RunEnding when settings.FinalBossHpStrategy
                == BossHpStrategy.MinimizeHpLoss
                => SolverText.Get("本场为最终 Boss 战。当前选择最低战损，会继续比较路线剩余血量；可在 设置 > 常规 > 幕末 Boss 中切换，重新计算后生效。点击本消息后不再提示"),
            BossHpRelief.RunEnding
                => SolverText.Get("本场为最终 Boss 战。当前选择通关优先，路线存活后优先保留资源；可在 设置 > 常规 > 幕末 Boss 中切换，重新计算后生效。点击本消息后不再提示"),
            _ => string.Empty,
        };
        bool changed = _bossHpStrategyHintButton.Visible != visible
            || !string.Equals(_bossHpStrategyHintButton.Text, text, StringComparison.Ordinal);
        _bossHpStrategyHintButton.Text = text;
        _bossHpStrategyHintButton.Visible = visible;
        if (changed)
            QueueResponsiveLayout();
    }

    private static void SetReviewText(string? text)
    {
        if (_reviewText == null)
            return;
        _reviewText.Visible = !string.IsNullOrEmpty(text);
        _reviewText.Text = text ?? string.Empty;
        RefreshStatisticsRowVisibility();
    }

    private static void ToggleDetails()
    {
        SetDetailsVisible(!_detailsVisible);
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=calculation_details visible={_detailsVisible}");
    }

    private static void SetDetailsVisible(bool visible)
    {
        _detailsVisible = visible;
        if (_detailsPanel != null)
            _detailsPanel.Visible = visible;
        if (_detailsText != null)
            _detailsText.Visible = visible;
        if (_detailsButton != null)
            _detailsButton.SetExpanded(visible);
        if (_routeScroll != null)
        {
            _routeScroll.CustomMinimumSize = new Vector2(
                0,
                visible
                    ? SolverUiTokens.Size.RouteViewportHeightWithDetails
                    : SolverUiTokens.Size.RouteViewportHeight);
        }
        QueueResponsiveLayout();
    }

    private static void QueueResponsiveLayout()
    {
        if (_panel == null || !GodotObject.IsInstanceValid(_panel))
            return;
        _remainingLayoutPasses = 2;
        if (_layoutQueued || _layoutPendingNextFrame)
            return;
        _layoutQueued = true;
        _deferredLayout.CallDeferred();
    }

    private static void ApplyResponsiveLayoutDeferred(PanelContainer panel)
    {
        if (!ReferenceEquals(panel, _panel))
            return;
        if (!GodotObject.IsInstanceValid(panel))
        {
            _layoutQueued = false;
            _remainingLayoutPasses = 0;
            _layoutPendingNextFrame = false;
            return;
        }

        ulong currentFrame = Godot.Engine.GetProcessFrames();
        if (currentFrame != _lastDeferredLayoutFrame)
        {
            _lastDeferredLayoutFrame = currentFrame;
            _deferredLayoutPassesInFrame = 0;
        }

        if (_deferredLayoutPassesInFrame >= MaxDeferredLayoutPassesPerFrame)
        {
            _layoutQueued = false;
            _layoutPendingNextFrame = true;
            return;
        }
        _deferredLayoutPassesInFrame++;
        ApplyResponsiveLayout();
        if (!ReferenceEquals(panel, _panel))
            return;
        if (--_remainingLayoutPasses > 0)
        {
            _deferredLayout.CallDeferred();
            return;
        }
        _layoutQueued = false;
        _remainingLayoutPasses = 0;
    }

    private static void SetCollapsed(bool collapsed)
    {
        if (collapsed && !_collapsed)
            _ = CommitPendingGrowthStrategy();
        _collapsed = collapsed;
        if (_collapseButton != null)
            _collapseButton.Text = collapsed ? SolverText.Get("+  展开") : SolverText.Get("−  收起");
        ApplyContentVisibility();
        ApplyResponsiveLayout();
    }

    private static void ApplyContentVisibility()
    {
        _actionBar?.Refresh(new SolverActionBarState(_collapsed, SolverController.IsSearching,
            SolverController.CanAdoptCurrentRoute || SolverController.IsAdoptingCurrentRoute,
            SolverController.HasRetainedRoute || SolverController.RouteFrozen));
        if (_potionStrategyButton != null)
            _potionStrategyButton.Visible = !_collapsed;
        if (_growthStrategyButton != null)
            _growthStrategyButton.Visible = !_collapsed;
        if (_relicStrategyButton != null) _relicStrategyButton.Visible = !_collapsed;
        if (_settingsButton != null)
            _settingsButton.Visible = !_collapsed;
        // Keep the same outcome controls and presentation state in both layouts.
        if (_routeOutcomePanel != null && _mainStack != null && _body != null)
        {
            Node parent = _collapsed ? _mainStack : _body;
            if (_routeOutcomePanel.GetParent() != parent)
            {
                _routeOutcomePanel.Reparent(parent);
                parent.MoveChild(_routeOutcomePanel, 0);
            }
        }
        if (_mainStack != null)
            _mainStack.Visible = !_settingsVisible || _collapsed;
        if (_body != null)
            _body.Visible = !_collapsed && !_settingsVisible;
        if (_rightResizeHandle != null)
            _rightResizeHandle.Visible = !_collapsed;
        if (_bottomResizeHandle != null)
            _bottomResizeHandle.Visible = !_collapsed;
        if (_cornerResizeHandle != null)
            _cornerResizeHandle.Visible = !_collapsed;
        if (_footerDivider != null)
            _footerDivider.Visible = !_collapsed && !_settingsVisible;
        if (!_collapsed && _settingsVisible)
            EnsureSettingsPanel();
        if (!_collapsed && !_settingsVisible && _potionStrategyVisible)
            EnsurePotionStrategyPanel();
        if (!_collapsed && !_settingsVisible && _growthStrategyVisible)
            EnsureGrowthStrategyPanel();
        if (!_collapsed && !_settingsVisible && _relicStrategyVisible)
            EnsureRelicStrategyPanel();
        if (_settingsPanel != null)
            _settingsPanel.Visible = !_collapsed && _settingsVisible;
        if (_potionStrategyPanel != null)
            _potionStrategyPanel.Visible = !_collapsed && !_settingsVisible && _potionStrategyVisible;
        if (_growthStrategyPanel != null)
            _growthStrategyPanel.Visible = !_collapsed && !_settingsVisible && _growthStrategyVisible;
        if (_relicStrategyPanel != null)
            _relicStrategyPanel.Visible = !_collapsed && !_settingsVisible && _relicStrategyVisible;
        RefreshBossHpStrategyHint();
        if (_settingsButton != null)
        {
            _settingsButton.Text = _settingsVisible ? SolverText.Get("返回") : SolverText.Get("设置");
            _settingsButton.AddThemeColorOverride(
                "font_color",
                _settingsVisible || SolverUiTokens.IsLightTheme
                    ? Accent
                    : SolverUiTokens.Palette.TextSecondary);
        }
        if (_potionStrategyButton != null)
        {
            _potionStrategyButton.AddThemeColorOverride(
                "font_color",
                _potionStrategyVisible || SolverUiTokens.IsLightTheme
                    ? Accent
                    : SolverUiTokens.Palette.TextSecondary);
        }
    }

    private static void ApplyResponsiveLayout()
    {
        if (_panel == null || _viewport == null
            || !GodotObject.IsInstanceValid(_panel)
            || !GodotObject.IsInstanceValid(_viewport))
        {
            return;
        }

        Vector2 viewportSize = _viewport.GetVisibleRect().Size;
        float edge = SolverUiTokens.Size.ResizeEdgeThickness;
        float availableWidth = Math.Max(0f, viewportSize.X - edge * 2f);
        float availableHeight = Math.Max(0f, viewportSize.Y - edge * 2f);
        Vector2 contentMinimum = _panel.GetCombinedMinimumSize();
        float defaultPrimaryWidth = Math.Min(
            SolverUiTokens.Size.ExpandedMaxWidth,
            Math.Max(SolverUiTokens.Size.ExpandedMinWidth, viewportSize.X * 0.58f));
        float minimumWidth = Math.Min(
            Math.Max(SolverSettings.MinimumOverlayWidth, contentMinimum.X),
            availableWidth);
        float width = _collapsed
            ? Math.Clamp(
                SolverUiTokens.Size.CollapsedWidth,
                Math.Min(contentMinimum.X, availableWidth),
                availableWidth)
            : Math.Clamp(_customPanelSize?.X ?? defaultPrimaryWidth, minimumWidth, availableWidth);

        float height;
        if (_collapsed)
        {
            height = Math.Clamp(
                SolverUiTokens.Size.CollapsedHeight,
                Math.Min(contentMinimum.Y, availableHeight),
                availableHeight);
        }
        else if (_customPanelSize is { } customSize)
        {
            float minimumHeight = Math.Min(
                Math.Max(SolverSettings.MinimumOverlayHeight, contentMinimum.Y),
                availableHeight);
            height = Math.Clamp(customSize.Y, minimumHeight, availableHeight);
        }
        else
        {
            float maximumHeight = _settingsVisible
                ? 540f
                : SolverUiTokens.Size.ExpandedMaxHeight;
            height = Math.Min(
                _panel.GetCombinedMinimumSize().Y,
                Math.Min(maximumHeight, availableHeight));
        }

        ApplyPanelBounds(viewportSize, width, height);
    }

    private static void ApplyPanelBounds(Vector2 viewportSize, float width, float height)
    {
        if (_panel == null)
            return;
        float edge = SolverUiTokens.Size.ResizeEdgeThickness;
        width = Math.Min(width, Math.Max(0f, viewportSize.X - edge * 2f));
        height = Math.Min(height, Math.Max(0f, viewportSize.Y - edge * 2f));
        float maxX = Math.Max(edge, viewportSize.X - width - edge);
        float maxY = Math.Max(edge, viewportSize.Y - height - edge);
        _panelPosition = new Vector2(
            Math.Clamp(_requestedPanelPosition.X, edge, maxX),
            Math.Clamp(_requestedPanelPosition.Y, edge, maxY));
        _panel.OffsetLeft = _panelPosition.X;
        _panel.OffsetTop = _panelPosition.Y;
        _panel.OffsetRight = _panelPosition.X + width;
        _panel.OffsetBottom = _panelPosition.Y + height;
        ApplyResizeHandleBounds(width, height);
        ApplyPotionStrategyBounds(viewportSize, width, height);
        ApplyStrategyBounds(_growthStrategyPanel, SolverGrowthStrategyPanel.PreferredWidth, viewportSize, width, height);
        ApplyStrategyBounds(_relicStrategyPanel, SolverRelicStrategyPanel.PreferredWidth, viewportSize, width, height);
    }

    private static void ApplyResizeHandleBounds(float panelWidth, float panelHeight)
    {
        bool visible = !_collapsed;
        float edge = SolverUiTokens.Size.ResizeEdgeThickness;
        float grip = SolverUiTokens.Size.ResizeGripSize;
        float cornerSize = Math.Min(grip, Math.Min(panelWidth, panelHeight));
        SetResizeHandleBounds(
            _rightResizeHandle,
            _panelPosition.X + panelWidth - edge,
            _panelPosition.Y,
            edge,
            Math.Max(0f, panelHeight - grip),
            visible);
        SetResizeHandleBounds(
            _bottomResizeHandle,
            _panelPosition.X,
            _panelPosition.Y + panelHeight - edge,
            Math.Max(0f, panelWidth - grip),
            edge,
            visible);
        SetResizeHandleBounds(
            _cornerResizeHandle,
            _panelPosition.X + panelWidth - cornerSize,
            _panelPosition.Y + panelHeight - cornerSize,
            cornerSize,
            cornerSize,
            visible);
    }

    private static void SetResizeHandleBounds(
        Control? handle,
        float x,
        float y,
        float width,
        float height,
        bool visible)
    {
        if (handle == null)
            return;
        handle.Visible = visible;
        handle.OffsetLeft = x;
        handle.OffsetTop = y;
        handle.OffsetRight = x + width;
        handle.OffsetBottom = y + height;
    }

    private static void ApplyPotionStrategyBounds(Vector2 viewportSize, float panelWidth, float panelHeight)
        => ApplyStrategyBounds(_potionStrategyPanel, SolverPotionStrategyPanel.PreferredWidth, viewportSize, panelWidth, panelHeight);

    private static void ApplyStrategyBounds(Control? sidebar, float preferredWidth, Vector2 viewportSize, float panelWidth, float panelHeight)
    {
        if (sidebar == null || !GodotObject.IsInstanceValid(sidebar))
            return;
        const float edge = 8f;
        float width = Math.Min(
            preferredWidth,
            Math.Max(0f, viewportSize.X - edge * 2f));
        float height = Math.Min(panelHeight, Math.Max(0f, viewportSize.Y - edge * 2f));
        float x = StrategySidebarX(
            _panelPosition.X,
            panelWidth,
            width,
            viewportSize.X,
            edge,
            SolverUiTokens.Spacing.Md);
        float y = Math.Clamp(
            _panelPosition.Y,
            edge,
            Math.Max(edge, viewportSize.Y - height - edge));
        sidebar.OffsetLeft = x;
        sidebar.OffsetTop = y;
        sidebar.OffsetRight = x + width;
        sidebar.OffsetBottom = y + height;
    }

    // Prefer the right side, then the left side, so a panel docked near the right screen edge opens
    // its sidebar outward instead of over its own route list. When neither side fits, the sidebar
    // sits against the screen edge of the roomier side, which minimizes how much it covers.
    internal static float StrategySidebarX(
        float panelX,
        float panelWidth,
        float sidebarWidth,
        float viewportWidth,
        float edge,
        float gap)
    {
        float maximumX = Math.Max(edge, viewportWidth - sidebarWidth - edge);
        float rightOfPanelX = panelX + panelWidth + gap;
        if (rightOfPanelX <= maximumX)
            return rightOfPanelX;
        float leftOfPanelX = panelX - gap - sidebarWidth;
        if (leftOfPanelX >= edge)
            return leftOfPanelX;
        float roomRight = viewportWidth - (panelX + panelWidth);
        return roomRight >= panelX ? maximumX : edge;
    }

    private static void OnHeaderGuiInput(InputEvent inputEvent)
    {
        if (_panel == null)
            return;
        if (inputEvent is InputEventMouseButton { ButtonIndex: MouseButton.Left } button)
        {
            if (button.Pressed)
            {
                _dragging = true;
                _dragOffset = _viewport!.GetMousePosition() - _panelPosition;
            }
            else
                CompletePointerGesture();
            return;
        }
        if (!_dragging || inputEvent is not InputEventMouseMotion)
            return;
        _requestedPanelPosition = _viewport!.GetMousePosition() - _dragOffset;
        ApplyPanelBounds(_viewport.GetVisibleRect().Size, _panel.Size.X, _panel.Size.Y);
    }

    private static void OnResizeHandleGuiInput(InputEvent inputEvent, ResizeEdge edge)
    {
        if (_panel == null || _viewport == null || _collapsed)
            return;
        if (inputEvent is InputEventMouseButton { ButtonIndex: MouseButton.Left } button)
        {
            if (button.Pressed)
            {
                _resizing = true;
                _dragging = false;
                _activeResizeEdge = edge;
                _resizeStartMousePosition = _viewport.GetMousePosition();
                _resizeStartPrimarySize = new Vector2(
                    Math.Max(SolverSettings.MinimumOverlayWidth, _panel.Size.X),
                    Math.Max(SolverSettings.MinimumOverlayHeight, _panel.Size.Y));
                _customPanelSize = _resizeStartPrimarySize;
                _lastResizeLayoutAt = System.Environment.TickCount64 - ResizeLayoutIntervalMilliseconds;
            }
            else
                CompletePointerGesture();
            return;
        }
        if (!_resizing || inputEvent is not InputEventMouseMotion)
            return;
        long now = System.Environment.TickCount64;
        if (now - _lastResizeLayoutAt < ResizeLayoutIntervalMilliseconds)
            return;
        _lastResizeLayoutAt = now;
        ResizeToMousePosition();
    }

    internal static void CompletePointerGesture()
    {
        if (_dragging)
        {
            _dragging = false;
            _requestedPanelPosition = _panelPosition;
            ApplyResponsiveLayout();
            SolverSettings.SetOverlayPosition(_requestedPanelPosition);
            Entry.Logger.Info(
                $"[CombatSolver/Test] UI_POSITION_SAVED x={_requestedPanelPosition.X:F1} y={_requestedPanelPosition.Y:F1}");
        }
        else if (_resizing)
        {
            ResizeToMousePosition();
            _resizing = false;
            _requestedPanelPosition = _panelPosition;
            ApplyResponsiveLayout();
            Vector2 customSize = _customPanelSize
                ?? throw new InvalidOperationException("Resize completed without a custom panel size.");
            SolverSettings.SetOverlayBounds(_requestedPanelPosition, customSize);
            Entry.Logger.Info(
                $"[CombatSolver/Test] UI_SIZE_SAVED x={_requestedPanelPosition.X:F1} y={_requestedPanelPosition.Y:F1} " +
                $"w={customSize.X:F1} h={customSize.Y:F1}");
        }
    }

    private static void ResizeToMousePosition()
    {
        if (_panel == null || _viewport == null)
            return;
        Vector2 viewportSize = _viewport.GetVisibleRect().Size;
        float edgeMargin = SolverUiTokens.Size.ResizeEdgeThickness;
        float maximumWidth = Math.Max(
            SolverSettings.MinimumOverlayWidth,
            viewportSize.X - _panelPosition.X - edgeMargin);
        float maximumHeight = Math.Max(
            SolverSettings.MinimumOverlayHeight,
            viewportSize.Y - _panelPosition.Y - edgeMargin);
        Vector2 contentMinimum = _panel.GetCombinedMinimumSize();
        Vector2 minimumSize = new(
            Math.Max(SolverSettings.MinimumOverlayWidth, contentMinimum.X),
            Math.Max(SolverSettings.MinimumOverlayHeight, contentMinimum.Y));
        Vector2 delta = _viewport.GetMousePosition() - _resizeStartMousePosition;
        _customPanelSize = ResizePanelSize(
            _activeResizeEdge,
            _resizeStartPrimarySize,
            delta,
            minimumSize,
            new Vector2(maximumWidth, maximumHeight));
        ApplyResponsiveLayout();
    }

    private static Vector2 ResizePanelSize(
        ResizeEdge edge,
        Vector2 startSize,
        Vector2 delta,
        Vector2 minimumSize,
        Vector2 maximumSize)
    {
        float width = edge is ResizeEdge.Right or ResizeEdge.BottomRight
            ? startSize.X + delta.X
            : startSize.X;
        float height = edge is ResizeEdge.Bottom or ResizeEdge.BottomRight
            ? startSize.Y + delta.Y
            : startSize.Y;
        return new Vector2(
            Math.Clamp(width, minimumSize.X, Math.Max(minimumSize.X, maximumSize.X)),
            Math.Clamp(height, minimumSize.Y, Math.Max(minimumSize.Y, maximumSize.Y)));
    }

    private static void ResetOverlayPosition()
    {
        _requestedPanelPosition = new Vector2(SolverUiTokens.Size.PanelMargin, SolverUiTokens.Size.PanelMargin);
        _panelPosition = _requestedPanelPosition;
        _customPanelSize = null;
        _resizing = false;
        ApplyResponsiveLayout();
    }

    private static void OnRecalculatePressed()
    {
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=recalculate");
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
        {
            if (host != null)
                Show(host, SolverText.Get("当前没有进行中的战斗。"));
            return;
        }
        SolverController.RequestSearch(host, state, SearchReason.Manual);
    }

    private static void OnFreezeRoutePressed()
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
            return;
        SolverController.SetRouteFrozen(host, state, !SolverController.RouteFrozen);
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=freeze_route enabled={SolverController.RouteFrozen}");
    }

    private static void OnStopSearchPressed()
    {
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=stop_search");
        if (NGame.Instance is { } host)
            SolverController.StopSearchByUser(host);
        RefreshControls();
    }

    private static void OnAdoptRoutePressed()
    {
        SolverController.AdoptCurrentRoute();
        RefreshControls();
    }

    private static void OnExecutePressed()
    {
        NGame? host = NGame.Instance;
        if (host != null && SolverController.IsSearching)
        {
            if (SolverController.CanApplyCurrentTurn)
                SolverController.ApplyCurrentTurn();
            return;
        }

        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=deploy");
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
        {
            if (host != null)
                Show(host, SolverText.Get("当前没有进行中的战斗。"));
            return;
        }
        SolverController.RequestDeploy(host, state);
        RefreshControls();
    }

    private static void OnFullAutoPressed()
    {
        Entry.Logger.Info("[CombatSolver/Test] UI_ACTION action=full_auto_toggle");
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
        {
            if (host != null)
                Show(host, SolverText.Get("当前没有进行中的战斗。"));
            return;
        }
        SolverController.SetFullAuto(host, state, !SolverController.FullAutoEnabled);
    }

    private static void OnTheftPolicyPressed(SolverTheftPolicy policy)
    {
        Entry.Logger.Info($"[CombatSolver/Test] UI_ACTION action=theft_policy policy={policy}");
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
            return;
        SolverController.SetTheftPolicy(host, state, policy);
        RefreshControls();
    }

    internal static async Task ExerciseCompactQolForTesting(CombatState combat)
    {
        static void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Compact UI: " + message);
        }
        NGame host = NGame.Instance ?? throw new InvalidOperationException("UI test requires a game host.");
        SolverSettingsData original = SolverSettings.Current;
        bool originalCollapsed = _collapsed;
        try
        {
            Check(!new SolverSettingsData().AutoEnableFullAuto, "opt-in default");
            Dictionary<int, int> lostByTurn = new() { [1] = 0, [2] = 7 };
            Dictionary<int, int> recoveredByTurn = new() { [1] = 5, [2] = 9 };
            var initialHp = SolverOverlaySnapshot.BattleHpTotalsForDisplay(
                0, 0, lostByTurn, recoveredByTurn, 1);
            var afterRegeneration = SolverOverlaySnapshot.BattleHpTotalsForDisplay(
                0, BattleDamageTracker.RecoveredOrGainedForDisplay(65, 70, 0),
                lostByTurn, recoveredByTurn, 2);
            Check(initialHp == (7, 14) && afterRegeneration == initialHp,
                "healing moves from future to actual without changing whole-route totals");
            Check(SolverOverlaySnapshot.BattleHpTotalsForDisplay(2, 5,
                    new Dictionary<int, int> { [1] = 2, [2] = 7 }, recoveredByTurn, 2)
                == (9, 14), "observed damage remains in the projected total");
            Check(SolverOverlaySnapshot.BattleHpTotalsForDisplay(7, 0,
                    new Dictionary<int, int> { [1] = 7, [2] = 0, [3] = 2, [5] = 3 },
                    new Dictionary<int, int>(), 3).ProjectedLoss == 12,
                "pending turn setup preserves already observed damage");
            SolverSettings.ApplyForTesting(original with { AutoEnableFullAuto = false, AutomaticCalculationEnabled = false });
            SolverController.BeginCombat(combat);
            EnsureCreated(host);
            RefreshControls();
            Check(!_autoEnableFullAutoSwitch!.ButtonPressed && !SolverController.FullAutoEnabled, "off at combat start");
            _autoEnableFullAutoSwitch.ButtonPressed = true;
            Check(SolverSettings.RoundTripForTesting(SolverSettings.Current).AutoEnableFullAuto, "switch persists");
            Check(!SolverController.FullAutoEnabled, "preference applies at next combat");
            SolverController.BeginCombat(combat);
            Check(SolverController.FullAutoEnabled && SolverController.PrepareAutomaticSearchForTurn(host, combat), "start with manual calculation preference");
            SolverController.SetAutomaticCalculationEnabled(false, persist: false);
            Check(SolverController.FullAutoEnabled && SolverController.ShouldAutomaticallySearchNextTurn,
                "turning off auto-calculate preserves full-auto continuation");
            SolverController.SetFullAuto(host, combat, false);
            RefreshControls();
            Check(!SolverController.PrepareAutomaticSearchForTurn(host, combat) && !SolverController.FullAutoEnabled
                && _autoEnableFullAutoSwitch.ButtonPressed, "manual stop remains stopped");
            SolverController.BeginCombat(combat);
            Check(SolverController.FullAutoEnabled, "next combat re-arms");
            _autoEnableFullAutoSwitch.ButtonPressed = false;
            SolverController.BeginCombat(combat);
            Check(!SolverController.FullAutoEnabled, "disabled preference applies next combat");

            SolverOverlaySnapshot snapshot = new(1, "UI test", SolverOverlayTone.Success, "", "", 0, 7, true,
                SolverText.Format($"本局扣血  已 {1}    预计 {7} HP"), 14, 2, false, [], "", false, null);
            ShowResult(host, snapshot with { RouteHpRecovered = 0, RoutePostCombatRelicHeal = 0 });
            Check(!_hpRecoveredOutcomeLabel!.Visible,
                "zero-healing route keeps the original compact summary");
            ShowResult(host, snapshot);
            Label outcome = _hpOutcomeLabel!;
            SetCollapsed(true);
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(outcome.IsVisibleInTree() && !_body!.Visible && _routeOutcomePanel!.GetParent() == _mainStack
                && outcome.Text == snapshot.HpOutcomeText && outcome.GetThemeColor("font_color") == Danger
                && snapshot.ProjectedBattleHpLost == 7, "collapsed loss and color");
            Check(_hpRecoveredOutcomeLabel!.IsVisibleInTree()
                && _hpRecoveredOutcomeLabel.Text == SolverText.Format($"路线回血  {14} HP")
                    + SolverText.Format($"　战后遗物  {2} HP"),
                "original conditional route healing label");
            ShowResult(host, snapshot with { HpOutcomeText = "0 HP", ProjectedBattleHpLost = 0 });
            Check(ReferenceEquals(outcome, _hpOutcomeLabel) && outcome.Text == "0 HP"
                && outcome.GetThemeColor("font_color") == Success,
                "live update uses the compact label");
            SetCollapsed(false);
            Check(_routeOutcomePanel!.GetParent() == _body && outcome.IsVisibleInTree(), "expanded placement restored");
            SetCollapsed(true);
            ShowSearching(host, 1, false, 0);
            Check(!outcome.Visible, "new search clears stale loss");
            ShowResult(host, snapshot with { ProjectedBattleHpLossKnown = false, HpOutcomeText = "? HP" });
            Check(outcome.IsVisibleInTree() && outcome.Text == "? HP"
                && outcome.GetThemeColor("font_color") == TextMuted, "unknown loss stays unknown");
            SetCollapsed(false);
            TogglePotionStrategy();
            Check(_potionStrategyPanel!.Visible, "potion panel opens");
            ((Button)_potionStrategyPanel.FindChild("CloseStrategyPanel", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            Check(!_potionStrategyPanel.Visible, "potion panel closes from its own corner");
            ToggleGrowthStrategy();
            Check(_growthStrategyPanel!.Visible, "growth panel opens");
            ((Button)_growthStrategyPanel.FindChild("CloseStrategyPanel", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            Check(!_growthStrategyPanel.Visible, "growth panel closes from its own corner");
            ToggleRelicStrategy();
            Check(_relicStrategyPanel!.Visible, "relic panel opens");
            ((Button)_relicStrategyPanel.FindChild("CloseStrategyPanel", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            Check(!_relicStrategyPanel.Visible, "relic panel closes from its own corner");
        }
        finally
        {
            SolverSettings.Update(original);
            SolverController.BeginCombat(combat);
            SetCollapsed(originalCollapsed);
            RefreshControls();
        }
    }

    internal static async Task ExercisePriorityUiForTesting(CombatState combat)
    {
        NGame host = NGame.Instance!;
        SolverSettingsData original = SolverSettings.Current;
        bool wasCollapsed = _collapsed;
        try
        {
            SolverSettings.ApplyForTesting(original with { AutomaticCalculationEnabled = false });
            ShowManualCalculationReady(host, false);
            _actionBar!.AssertLayoutForTesting();
            RefreshControls();
            if (_solverEnabledButton!.GetParent().Name != "Header"
                || _theftPolicyControls!.GetParent() != _body)
                throw new InvalidOperationException("Action controls were not separated from header, strategy and maintenance controls.");
            _solverEnabledButton!.EmitSignal(BaseButton.SignalName.Pressed);
            if (!SolverController.SolverDisabled || _solverEnabledButton.Text != SolverText.Get("求解器：关"))
                throw new InvalidOperationException("Main solver toggle did not disable the solver.");
            _solverEnabledButton.EmitSignal(BaseButton.SignalName.Pressed);
            if (SolverController.SolverDisabled)
                throw new InvalidOperationException("Main solver toggle did not re-enable the solver.");
            SolverController.Reset("test_sl_panel_loss");
            SolverController.MonitorCombatPresence();
            if (!IsVisible || SolverController.IsSearching)
                throw new InvalidOperationException("SL panel recovery ignored manual calculation preference.");
            SolverOverlaySnapshot snapshot = new(1, "UI test", SolverOverlayTone.Success, "", "", 0, 0, true,
                "0 HP", 0, 0, false, [], "", false, null)
            { UnrecoveredLootText = SolverText.Format($"预计未追回：{1} 张牌 / {30} 金币") };
            ShowResult(host, snapshot);
            SetCollapsed(true);
            if (!_stolenResourceOutcomeLabel!.IsVisibleInTree()
                || _stolenResourceOutcomeLabel.GetIndex() >= _hpOutcomeLabel!.GetIndex())
                throw new InvalidOperationException("Unrecovered loot was not shown before HP loss in collapsed layout.");
            if (_routeOutcomePanel!.GetParent() != _mainStack)
                throw new InvalidOperationException("Collapsed layout lost its result card.");
            SetCollapsed(false);
            if (_routeOutcomePanel.GetParent() != _body || _routeOutcomePanel.GetIndex() != 0)
                throw new InvalidOperationException("Expanded result card was not restored above search status.");
            ShowSearching(host, 1, false, 0);
            if (_stolenResourceOutcomeLabel.Visible)
                throw new InvalidOperationException("New search retained stale loot warning.");
            SolverSettingsPanel settings = new();
            host.AddChild(settings);
            try
            {
                await settings.AssertResponsiveHeightForTesting();
                if (!settings.ExerciseThresholdOutsideClickForTesting())
                    throw new InvalidOperationException("Moved performance threshold failed to save on focus loss.");
            }
            finally { host.RemoveChild(settings); settings.QueueFree(); }
            await ExerciseTextInputHotkeysForTesting(host);
        }
        finally
        {
            SolverSettings.Update(original);
            SolverController.SetSolverDisabled(original.SolverDisabled, persist: false);
            SetCollapsed(wasCollapsed);
        }
    }

    internal static async Task ExerciseTextInputHotkeysForTesting(Node host)
    {
        SubViewport viewport = new() { Size = new Vector2I(800, 600), HandleInputLocally = true };
        host.AddChild(viewport);
        try
        {
            SolverOverlayInputBridge bridge = new();
            viewport.AddChild(bridge);
            SolverSettingsPanel settings = new();
            LineEdit line = new();
            settings.AddChild(line);
            viewport.AddChild(settings);

            bool PushKey(Key key, bool pressed = true, uint unicode = 0, bool shortcut = false)
            {
                using InputEventKey input = new()
                {
                    Keycode = key,
                    Pressed = pressed,
                    Unicode = unicode,
                    CtrlPressed = shortcut && !OperatingSystem.IsMacOS(),
                    MetaPressed = shortcut && OperatingSystem.IsMacOS(),
                };
                viewport.PushInput(input, true);
                return viewport.IsInputHandled();
            }

            line.GrabFocus();
            line.Edit();
            using InputEventKey arrow = new() { Keycode = Key.Left, Pressed = true };
            if (SolverTextInputPatch.Prefix(bridge, arrow)
                || !PushKey(Key.F13) || !PushKey(Key.F13, pressed: false)
                || !PushKey(Key.A, unicode: 'a') || line.Text != "a")
                throw new InvalidOperationException("Settings text focus did not preserve editing and block hotkeys.");
            line.ReleaseFocus();
            if (!SolverTextInputPatch.Prefix(bridge, arrow) || PushKey(Key.F13))
                throw new InvalidOperationException("Releasing text focus did not restore key propagation.");

            bool hadOpenDialog = BugReportUploadDialog.IsOpen;
            BugReportUploadDialog dialog = new(string.Empty);
            viewport.AddChild(dialog);
            TextEdit description = dialog.FindChild("Description", recursive: true, owned: false) as TextEdit
                ?? throw new InvalidOperationException("Missing upload description editor.");
            if (!description.HasFocus() || !PushKey(Key.F13) || !PushKey(Key.F13, pressed: false)
                || !PushKey(Key.A, unicode: 'a') || !PushKey(Key.Enter) || description.Text != "a\n"
                || !PushKey(Key.Backspace) || !PushKey(Key.A, shortcut: true) || description.GetSelectedText() != "a")
                throw new InvalidOperationException("Upload description did not preserve editing and block hotkeys.");

            dialog.Visible = false;
            if (description.HasFocus() || BugReportUploadDialog.IsOpen != hadOpenDialog || PushKey(Key.F13))
                throw new InvalidOperationException("Hiding the upload dialog did not restore key propagation.");
            dialog.Visible = true;
            description.GrabFocus();
            if (!PushKey(Key.Escape) || dialog.IsQueuedForDeletion()
                || !PushKey(Key.Escape, pressed: false) || !dialog.IsQueuedForDeletion())
                throw new InvalidOperationException("Escape did not close the upload dialog and consume both key events.");
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            if (GodotObject.IsInstanceValid(dialog) || BugReportUploadDialog.IsOpen != hadOpenDialog || PushKey(Key.F13))
                throw new InvalidOperationException("Freeing the upload dialog did not restore key propagation.");
        }
        finally
        {
            viewport.QueueFree();
        }
    }

    internal static async Task<bool> ExerciseGrowthPolicyUiForTesting()
    {
        EnsureCreated(NGame.Instance ?? throw new InvalidOperationException("Growth UI test requires an active game."));
        SolverSettingsData originalPolicy = SolverSettings.Current;
        bool originalGrowth = _growthStrategyVisible;
        bool originalPotion = _potionStrategyVisible;
        bool originalSettings = _settingsVisible;
        bool originalCollapsed = _collapsed;
        try
        {
            SolverSettings.ApplyForTesting(originalPolicy with { AutomaticCalculationEnabled = false });
            if (!_growthStrategyVisible)
                ToggleGrowthStrategy();
            ApplyResponsiveLayout();
            await _growthStrategyPanel!.ToSignal(_growthStrategyPanel.GetTree(), SceneTree.SignalName.ProcessFrame);
            await _growthStrategyPanel.ToSignal(_growthStrategyPanel.GetTree(), SceneTree.SignalName.ProcessFrame);
            Rect2 bounds = _growthStrategyPanel.GetGlobalRect();
            Vector2 viewport = _viewport!.GetVisibleRect().Size;
            bool growthValid = _growthStrategyButton != null && _growthStrategyPanel.Visible
                && ReferenceEquals(_growthStrategyPanel.GetParent(), _layer)
                && !_potionStrategyVisible && !_settingsVisible
                && bounds.Position.X >= 0 && bounds.Position.Y >= 0
                && bounds.End.X <= viewport.X && bounds.End.Y <= viewport.Y
                && _growthStrategyPanel.SettingsConfiguredForTesting
                && ExerciseAcceptableBattleHpLossSettingsForTesting()
                && _growthStrategyPanel.ExerciseOutsideClickForTesting();
            ToggleSettings();
            await _settingsPanel!.ToSignal(_settingsPanel.GetTree(), SceneTree.SignalName.ProcessFrame);
            return growthValid && _settingsPanel.ExerciseThresholdOutsideClickForTesting();
        }
        finally
        {
            SolverSettings.ApplyForTesting(originalPolicy);
            _settingsPanel?.Reload();
            _growthStrategyPanel?.Refresh(false);
            _growthStrategyVisible = originalGrowth;
            _potionStrategyVisible = originalPotion;
            _settingsVisible = originalSettings;
            SetCollapsed(originalCollapsed);
            ApplyContentVisibility();
            QueueResponsiveLayout();
        }
    }

    private static bool CommitPendingGrowthStrategy()
        => !_growthStrategyVisible
            || _growthStrategyPanel == null
            || !GodotObject.IsInstanceValid(_growthStrategyPanel)
            || _growthStrategyPanel.CommitPending();

    private static void ToggleGrowthStrategy()
    {
        _relicStrategyVisible = false;
        if (_settingsVisible && _settingsPanel?.CommitPending() == false)
            return;
        if (!CommitPendingGrowthStrategy())
            return;
        if (_collapsed)
            SetCollapsed(false);
        _settingsVisible = false;
        _potionStrategyVisible = false;
        _growthStrategyVisible = !_growthStrategyVisible;
        if (_growthStrategyVisible)
            EnsureGrowthStrategyPanel();
        RefreshControls();
        ApplyContentVisibility();
        QueueResponsiveLayout();
    }

    private static void OnBrightestFlameLimitChanged(int? limit)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
        {
            SolverController.SetBrightestFlameLimit(host, state, limit);
            return;
        }
        SolverSettingsData current = SolverSettings.Current;
        if (current.BrightestFlameMaxHpLossLimit == limit)
            return;
        SolverSettings.Update(current with { BrightestFlameMaxHpLossLimit = limit });
        RefreshControls();
    }

    private static void OnRetainCardRandomnessRulesChanged(
        IReadOnlyList<RetainCardRandomnessRule> rules)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
        {
            SolverController.SetRetainCardRandomnessRules(host, state, rules);
            return;
        }
        SolverSettingsData current = SolverSettings.Current;
        RetainCardRandomnessRule[] normalized = RetainCardRandomnessPolicy.Normalize(rules);
        if (current.RetainCardRandomnessRules.SequenceEqual(normalized))
            return;
        SolverSettings.Update(current with { RetainCardRandomnessRules = normalized });
        RefreshControls();
    }

    private static void OnGrowthPolicyChanged(GrowthValues budgets)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
        {
            SolverController.SetGrowthPolicy(host, state, budgets);
            return;
        }
        SolverSettingsData current = SolverSettings.Current;
        if (current.GrowthBudgets == budgets)
            return;
        SolverSettings.Update(current with { GrowthBudgets = budgets });
        RefreshControls();
    }

    private static void ToggleRelicStrategy()
    {
        if (_settingsVisible && _settingsPanel?.CommitPending() == false) return;
        if (!CommitPendingGrowthStrategy()) return;
        if (_collapsed) SetCollapsed(false);
        _settingsVisible = false;
        _potionStrategyVisible = false;
        _growthStrategyVisible = false;
        _relicStrategyVisible = !_relicStrategyVisible;
        if (_relicStrategyVisible)
            EnsureRelicStrategyPanel();
        RefreshControls();
        ApplyContentVisibility();
        QueueResponsiveLayout();
    }

    internal static async Task<bool> ExerciseRelicPanelForTesting()
    {
        EnsureCreated(NGame.Instance ?? throw new InvalidOperationException("Relic UI needs a game."));
        ToggleRelicStrategy();
        ApplyResponsiveLayout();
        await _relicStrategyPanel!.ToSignal(_relicStrategyPanel.GetTree(), SceneTree.SignalName.ProcessFrame);
        await _relicStrategyPanel.ToSignal(_relicStrategyPanel.GetTree(), SceneTree.SignalName.ProcessFrame);
        Rect2 bounds = _relicStrategyPanel.GetGlobalRect();
        Vector2 viewport = _viewport!.GetVisibleRect().Size;
        bool valid = _relicStrategyPanel.Visible && !_growthStrategyVisible && !_potionStrategyVisible
            && _relicStrategyButton!.GetIndex() == _growthStrategyButton!.GetIndex() + 1
            && bounds.Position.X >= 0 && bounds.Position.Y >= 0 && bounds.End.X <= viewport.X && bounds.End.Y <= viewport.Y;
        ToggleGrowthStrategy();
        valid &= !_relicStrategyPanel.Visible && _growthStrategyPanel!.Visible;
        EnsurePotionStrategyPanel();
        ApplyOverlayOpacity();
        foreach (PanelContainer strategy in new PanelContainer[] { _relicStrategyPanel, _growthStrategyPanel!, _potionStrategyPanel! })
        {
            valid &= strategy.Modulate.A == 1f && ((StyleBoxFlat)strategy.GetThemeStylebox("panel")).BgColor.A == 1f;
            IEnumerable<Node> Descendants(Node node) => node.GetChildren().SelectMany(child => new[] { child }.Concat(Descendants(child)));
            valid &= Descendants(strategy).OfType<LineEdit>().All(edit => edit.GetThemeFontSize("font_size") == 16);
        }
        ToggleGrowthStrategy();
        return valid;
    }

    private static void OnRelicPolicyChanged(bool enabled, RelicCounterRule[] rules)
    {
        var host = NGame.Instance;
        var state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
        {
            SolverController.SetRelicCounterPolicy(host, state, enabled, rules);
            return;
        }
        RelicCounterRule[] copied = RelicCounterPolicy.ValidateAndCopy(rules);
        SolverSettingsData current = SolverSettings.Current;
        if (current.RelicStrategyEnabled == enabled && current.RelicCounterRules.SequenceEqual(copied))
            return;
        SolverSettings.Update(current with { RelicStrategyEnabled = enabled, RelicCounterRules = copied });
        RefreshControls();
    }

    private static void OnIgnoreLongTermRewardsChanged(bool ignore)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
        {
            SolverController.SetIgnoreLongTermRewards(host, state, ignore);
            return;
        }
        SolverSettingsData current = SolverSettings.Current;
        if (current.IgnoreLongTermRewards == ignore)
            return;
        SolverSettings.Update(current with { IgnoreLongTermRewards = ignore });
        RefreshControls();
    }

    private static void OnPotionDirectiveChanged(
        int slot,
        string potionId,
        SolverPotionDirective directive)
    {
        Entry.Logger.Info(
            $"[CombatSolver/Test] UI_ACTION action=potion_directive slot={slot} " +
            $"potion={potionId} directive={directive}");
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
            return;
        SolverController.SetPotionDirective(host, state, slot, potionId, directive);
        _potionStrategyPanel?.Invalidate();
        RefreshControls();
    }

    private static void OnPotionRewardPredictionChanged(bool enabled)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host != null && state != null && CombatManager.Instance.IsInProgress)
            SolverController.SetPotionRewardPrediction(host, state, enabled);
        else
            SolverSettings.Update(SolverSettings.Current with { PredictPotionReward = enabled });
    }

    private static void OnPotionPresetRequested(PotionStrategyPreset preset)
    {
        NGame? host = NGame.Instance;
        CombatState? state = CombatManager.Instance.DebugOnlyGetState();
        if (host == null || state == null || !CombatManager.Instance.IsInProgress)
            return;
        SolverController.SetPotionPreset(host, state, preset);
        _potionStrategyPanel?.Invalidate();
        RefreshControls();
    }

}

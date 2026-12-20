using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Events;

namespace CombatSolver;

internal sealed partial class SolverGrowthStrategyPanel : PanelContainer
{
    internal const float PreferredWidth = 390f;
    private readonly Dictionary<GrowthSource, SpinBox> _budgets = [];
    private readonly List<(GrowthSourceHandle Source, SpinBox Input)> _extraBudgets = [];
    private readonly CheckButton _ignoreLongTermRewards;
    private readonly CheckButton _limitBrightestFlame;
    private readonly SpinBox _brightestFlameLimit;
    private readonly Button _retainCardsToggle;
    private readonly VBoxContainer _retainCardsContent;
    private readonly CheckButton _retainCardsNeverPlayAll;
    private readonly Dictionary<string, (CheckButton PauseOnChoice, CheckButton NeverPlay, CheckButton RequireMinPlays, SpinBox MinPlays)> _retainCardToggles = [];
    private bool _refreshing;
    private bool _disabled;

    public event Action<GrowthValues>? PolicyChanged;
    public event Action<int?>? BrightestFlameLimitChanged;
    public event Action<IReadOnlyList<RetainCardRandomnessRule>>? RetainCardRandomnessRulesChanged;
    public event Action? CloseRequested;

    /// <summary>「不考虑局外收益」这个总开关变了。</summary>
    public event Action<bool>? IgnoreLongTermRewardsChanged;

    public SolverGrowthStrategyPanel()
    {
        Name = "GrowthStrategyPanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        CustomMinimumSize = new Vector2(PreferredWidth, 0);
        AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.Surface, SolverUiTokens.Palette.BorderSubtle,
            SolverUiTokens.Radius.Medium, SolverUiTokens.Spacing.Sm, SolverUiTokens.Spacing.Sm));
        VBoxContainer layout = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        layout.AddThemeConstantOverride("separation", 12);
        Label heading = SolverUiTokens.CreateLabel(SolverText.Get("成长策略"), 18, SolverUiTokens.Palette.TextPrimary);
        heading.Name = "StrategyHeading";
        heading.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        HBoxContainer headingRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headingRow.AddChild(heading);
        Button close = SolverUiTokens.CreateButton(SolverText.Get("收起"), SolverButtonStyle.Secondary);
        close.Name = "CloseStrategyPanel";
        close.Pressed += () => CloseRequested?.Invoke();
        headingRow.AddChild(close);
        layout.AddChild(headingRow);
        HBoxContainer ignoreRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        Label ignoreLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("不考虑局外收益"), SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        ignoreLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        ignoreLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        ignoreRow.AddChild(ignoreLabel);
        _ignoreLongTermRewards = SolverSettingsPanel.CreateToggle();
        _ignoreLongTermRewards.Name = "IgnoreLongTermRewards";
        _ignoreLongTermRewards.TooltipText =
            SolverText.Get("打开后，金币、永久升级这类只在战斗之外兑现的收益一律不参与打分：既不付出任何战损去换，")
            + SolverText.Get("也不再靠它们在搜索里保留路线。白拿的收益照样拿——最终选择里它仍然排在战损之后当平局的分先手。")
            + SolverText.Get("后期没有商店、不需要这些收益时打开它；收益额度暂停生效，最大生命消耗限制仍然有效。");
        ignoreRow.AddChild(_ignoreLongTermRewards);
        VBoxContainer flameRows = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        CardModel flame = ModelDb.Card<BrightestFlame>();
        HBoxContainer flameToggleRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        Label flameLabel = SolverUiTokens.CreateLabel(SolverText.Format($"限制{flame.Title}的最大生命消耗"), SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        flameLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        flameLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        flameToggleRow.AddChild(flameLabel);
        _limitBrightestFlame = SolverSettingsPanel.CreateToggle();
        _limitBrightestFlame.Name = "LimitBrightestFlame";
        _limitBrightestFlame.TooltipText = SolverText.Get("关闭时不限；开启后按整场战斗累计消耗计算，重算和跨回合不会恢复额度。修改后重新计算路线。");
        flameToggleRow.AddChild(_limitBrightestFlame);
        flameRows.AddChild(flameToggleRow);
        _brightestFlameLimit = AddBudgetRow(flameRows, SolverText.Get("每场最多消耗"), flame.Portrait, 1000);
        _brightestFlameLimit.Name = "BrightestFlameMaxHpLossLimit";
        _brightestFlameLimit.TooltipText = SolverText.Get("至亮之焰每场允许消耗的最大生命总量。0 表示求解器不再使用；已手动消耗的额度也计入，其他来源增加最大生命不会返还额度。");
        _limitBrightestFlame.Toggled += _ => PublishFlameLimit();
        _brightestFlameLimit.ValueChanged += _ => PublishFlameLimit();
        Label allowanceLabel = SolverUiTokens.CreateLabel(SolverText.Get("每次收益允许的额外战损"), SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        allowanceLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        ScrollContainer scroll = new()
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            CustomMinimumSize = new Vector2(0, 160),
        };
        VBoxContainer rows = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Sm);
        flameRows.AddThemeConstantOverride("separation", 8);
        rows.AddChild(ignoreRow);
        rows.AddChild(flameRows);
        VBoxContainer retainCards = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        retainCards.AddThemeConstantOverride("separation", 8);
        _retainCardsToggle = SolverUiTokens.CreateButton(
            "+  " + SolverText.Get("保留卡牌随机数"), SolverButtonStyle.Secondary);
        _retainCardsToggle.Name = "RetainCardRandomnessToggle";
        _retainCardsToggle.Alignment = HorizontalAlignment.Left;
        _retainCardsToggle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _retainCardsToggle.TooltipText = SolverText.Get(
            "随机印牌会消耗战斗内的卡牌生成随机数。开启后搜索可以跳过这些牌，"
            + "或者在全自动打出后把选牌界面交还给你，让随机数留给下一场战斗。");
        retainCards.AddChild(_retainCardsToggle);
        _retainCardsContent = new VBoxContainer
        {
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _retainCardsToggle.Pressed += () => SetRetainCardsExpanded(!_retainCardsContent.Visible);
        _retainCardsContent.AddThemeConstantOverride("separation", 8);
        HBoxContainer neverPlayAllRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        neverPlayAllRow.AddThemeConstantOverride("separation", 8);
        Label neverPlayAllLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("不打出以下所有牌"),
            SolverUiTokens.Type.Body,
            SolverUiTokens.Palette.TextPrimary);
        neverPlayAllLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        neverPlayAllLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        neverPlayAllLabel.TooltipText = SolverText.Get(
            "打开后自动开启下方所有支持卡牌的「不打出该卡牌」，并关闭对应卡牌的「至少打出」；"
            + "手动关闭本开关会关闭所有卡牌的不打出；单独关闭某张牌时，本开关自动关闭，其他卡牌保持不变。");
        _retainCardsNeverPlayAll = SolverSettingsPanel.CreateToggle();
        _retainCardsNeverPlayAll.Name = "RetainCardNeverPlayAll";
        _retainCardsNeverPlayAll.TooltipText = neverPlayAllLabel.TooltipText;
        _retainCardsNeverPlayAll.Toggled += OnRetainCardsNeverPlayAllToggled;
        neverPlayAllRow.AddChild(neverPlayAllLabel);
        neverPlayAllRow.AddChild(_retainCardsNeverPlayAll);
        _retainCardsContent.AddChild(neverPlayAllRow);
        foreach (string cardId in RetainCardRandomnessPolicy.SupportedCardIds)
            _retainCardsContent.AddChild(CreateRetainCardRow(cardId));
        retainCards.AddChild(_retainCardsContent);
        rows.AddChild(retainCards);
        rows.AddChild(new HSeparator());
        rows.AddChild(allowanceLabel);
        foreach (GrowthSource source in Enum.GetValues<GrowthSource>())
        {
            CardModel card = SourceCard(source);
            string title = source == GrowthSource.Goopy
                ? ModelDb.Enchantment<Goopy>().Title.GetFormattedText() + (SolverText.IsEnglish ? " " : "") + card.Title
                : card.Title;
            SpinBox input = AddBudgetRow(rows, title, card.Portrait, 1000);
            input.Name = source.ToString();
            input.TooltipText = SolverText.Format($"{title}：每次实际获得局外收益允许的额外战损（HP）。0 仍优先获取同等战损下的收益；多次成功触发逐次累计。");
            _budgets.Add(source, input);
            input.ValueChanged += _ => Publish();
        }
        // 第三方登记的来源排在原版行之后，按登记顺序。
        foreach (GrowthSourceMirrors.Entry entry in GrowthSourceMirrors.All)
        {
            (string title, Texture2D? portrait) = ResolveThirdPartyRow(entry);
            SpinBox input = AddBudgetRow(rows, title, portrait, 1000);
            input.Name = entry.Id;
            input.TooltipText = SolverText.Format($"{title}：每次实际获得局外收益允许的额外战损（HP）。0 仍优先获取同等战损下的收益；多次成功触发逐次累计。");
            _extraBudgets.Add((new GrowthSourceHandle(entry.Id), input));
            input.ValueChanged += _ => Publish();
        }
        scroll.AddChild(rows);
        layout.AddChild(scroll);
        AddChild(layout);
        SolverUiTokens.StyleStrategyPanel(this);
        _ignoreLongTermRewards.Toggled += ignore =>
        {
            if (_refreshing)
                return;
            IgnoreLongTermRewardsChanged?.Invoke(ignore);
        };
        Refresh(false);
    }

    private static CardModel SourceCard(GrowthSource source) => source switch
    {
        GrowthSource.HandOfGreed => ModelDb.Card<HandOfGreed>(),
        GrowthSource.TheHunt => ModelDb.Card<TheHunt>(),
        GrowthSource.Feed => ModelDb.Card<Feed>(),
        GrowthSource.Royalties => ModelDb.Card<Royalties>(),
        GrowthSource.Alchemize => ModelDb.Card<Alchemize>(),
        GrowthSource.GeneticAlgorithm => ModelDb.Card<GeneticAlgorithm>(),
        GrowthSource.TheScythe => ModelDb.Card<TheScythe>(),
        GrowthSource.Goopy => ModelDb.Card<DefendIronclad>(),
        GrowthSource.ForbiddenGrimoire => ModelDb.Card<ForbiddenGrimoire>(),
        GrowthSource.MadScience => ImprovementMadScience(),
        GrowthSource.ShowOff => ModelDb.Card<ShowOff>(),
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    private static MadScience ImprovementMadScience()
    {
        MadScience card = (MadScience)ModelDb.Card<MadScience>().ToMutable();
        card.TinkerTimeType = CardType.Power;
        card.TinkerTimeRider = TinkerTime.RiderEffect.Improvement;
        return card;
    }

    /// <summary>
    /// 取第三方来源这一行的标题和图标。取牌函数是 mod 提供的，抛异常不该连带整个侧栏起不来：
    /// 这一行退化成「没有图标、标题显示 id」，额度照样能填、照样进搜索。
    /// </summary>
    private static (string Title, Texture2D? Portrait) ResolveThirdPartyRow(GrowthSourceMirrors.Entry entry)
    {
        try
        {
            CardModel card = entry.Card();
            return (entry.Title?.Invoke(card) ?? card.Title, card.Portrait);
        }
        catch (Exception exception)
        {
            Entry.Logger.Warn(
                $"[CombatSolver] 第三方成长来源 {entry.Id} 的取牌或取标题函数抛了异常，"
                + $"这一行退化成纯文字：{exception}");
            return (entry.Id, null);
        }
    }

    private static SpinBox AddBudgetRow(VBoxContainer parent, string title, Texture2D? texture, int maximum)
    {
        PanelContainer card = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(SolverUiTokens.Palette.SurfaceRaised,
            SolverUiTokens.Palette.BorderSubtle, SolverUiTokens.Radius.Medium, 10, 8));
        HBoxContainer row = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 48) };
        row.AddThemeConstantOverride("separation", 12);
        if (texture != null)
            row.AddChild(new TextureRect
            {
                Texture = texture, CustomMinimumSize = new Vector2(44, 44),
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            });
        Label label = SolverUiTokens.CreateLabel(title, SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        row.AddChild(label);
        SpinBox input = new()
        {
            MinValue = 0, MaxValue = maximum, Step = 1, Rounded = true,
            CustomMinimumSize = new Vector2(112, 40), SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Suffix = "HP", UpdateOnTextChanged = false,
        };
        row.AddChild(input);
        input.GetLineEdit().FocusExited += input.Apply;
        card.AddChild(row);
        parent.AddChild(card);
        return input;
    }

    private Control CreateRetainCardRow(string cardId)
    {
        CardModel card = RetainCardModel(cardId);
        PanelContainer panel = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            SolverUiTokens.Palette.SurfaceRaised, SolverUiTokens.Palette.BorderSubtle,
            SolverUiTokens.Radius.Medium, 10, 8));
        VBoxContainer layout = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        layout.AddThemeConstantOverride("separation", 4);

        HBoxContainer titleRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleRow.AddThemeConstantOverride("separation", 10);
        if (card.Portrait != null)
        {
            titleRow.AddChild(new TextureRect
            {
                Texture = card.Portrait,
                CustomMinimumSize = new Vector2(36, 36),
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            });
        }
        Label title = SolverUiTokens.CreateLabel(
            card.Title, SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        titleRow.AddChild(title);
        layout.AddChild(titleRow);

        HBoxContainer options = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        options.AddThemeConstantOverride("separation", 8);
        CheckButton pauseOnChoice = SolverSettingsPanel.CreateToggle();
        pauseOnChoice.Name = $"RetainCardPauseOnChoice_{cardId}";
        pauseOnChoice.TooltipText = SolverText.Get(
            "全自动打出这张牌、进入选牌界面后暂停全自动，把本次选牌交还给你。");
        Label pauseLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("选牌时暂停"), SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextSecondary);
        pauseLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        pauseLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        options.AddChild(pauseLabel);
        options.AddChild(pauseOnChoice);

        CheckButton neverPlay = SolverSettingsPanel.CreateToggle();
        neverPlay.Name = $"RetainCardNeverPlay_{cardId}";
        neverPlay.TooltipText = SolverText.Get(
            "搜索不再考虑打出这张牌（包括全自动执行）；修改后立即重新计算路线。");
        Label neverPlayLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("不打出该卡牌"), SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextSecondary);
        neverPlayLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        neverPlayLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        options.AddChild(neverPlayLabel);
        options.AddChild(neverPlay);
        layout.AddChild(options);

        HBoxContainer minPlaysRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        minPlaysRow.AddThemeConstantOverride("separation", 8);
        Label minPlaysLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("至少打出"), SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextSecondary);
        minPlaysLabel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        minPlaysLabel.TooltipText = SolverText.Get(
            "开启后，搜索会至少打出这张牌指定次数；在满足前不会击杀所有敌人结束战斗，"
            + "即使找不到生还路线也会优先满足次数要求，否则改用打出次数最多的路线。");
        minPlaysRow.AddChild(minPlaysLabel);
        SpinBox minPlaysInput = new()
        {
            Name = $"RetainCardMinPlaysCount_{cardId}",
            MinValue = RetainCardRandomnessPolicy.MinimumMinPlays,
            MaxValue = RetainCardRandomnessPolicy.MaximumMinPlays,
            Step = 1,
            Rounded = true,
            Value = RetainCardRandomnessPolicy.MinimumMinPlays,
            CustomMinimumSize = new Vector2(84, 32),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            UpdateOnTextChanged = false,
            TooltipText = SolverText.Get("至少打出的次数（正整数，默认 1）。"),
        };
        minPlaysInput.GetLineEdit().FocusExited += minPlaysInput.Apply;
        minPlaysRow.AddChild(minPlaysInput);
        Label minPlaysUnitLabel = SolverUiTokens.CreateLabel(
            SolverText.Get("次"), SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextSecondary);
        minPlaysUnitLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        minPlaysUnitLabel.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        minPlaysRow.AddChild(minPlaysUnitLabel);
        CheckButton requireMinPlays = SolverSettingsPanel.CreateToggle();
        requireMinPlays.Name = $"RetainCardMinPlays_{cardId}";
        requireMinPlays.TooltipText = minPlaysLabel.TooltipText;
        minPlaysRow.AddChild(requireMinPlays);
        layout.AddChild(minPlaysRow);

        _retainCardToggles[cardId] = (pauseOnChoice, neverPlay, requireMinPlays, minPlaysInput);
        pauseOnChoice.Toggled += pressed => OnRetainCardOptionToggled(cardId, retainOption: 0, pressed);
        neverPlay.Toggled += pressed => OnRetainCardOptionToggled(cardId, retainOption: 1, pressed);
        requireMinPlays.Toggled += pressed => OnRetainCardOptionToggled(cardId, retainOption: 2, pressed);
        minPlaysInput.ValueChanged += _ => PublishRetainCardRandomness();
        panel.AddChild(layout);
        return panel;
    }

    private static CardModel RetainCardModel(string cardId) => cardId switch
    {
        RetainCardRandomnessPolicy.DiscoveryCardId => ModelDb.Card<Discovery>(),
        RetainCardRandomnessPolicy.AbundanceCardId => ModelDb.Card<Abundance>(),
        RetainCardRandomnessPolicy.SplashCardId => ModelDb.Card<Splash>(),
        _ => throw new ArgumentOutOfRangeException(nameof(cardId), cardId, "Unknown retain-card-randomness card."),
    };

    private void SetRetainCardsExpanded(bool expanded)
    {
        _retainCardsContent.Visible = expanded;
        _retainCardsToggle.Text =
            (expanded ? "−  " : "+  ") + SolverText.Get("保留卡牌随机数");
    }

    private void OnRetainCardOptionToggled(string cardId, int retainOption, bool pressed)
    {
        if (_refreshing)
            return;
        (CheckButton PauseOnChoice, CheckButton NeverPlay, CheckButton RequireMinPlays, SpinBox MinPlays) toggles =
            _retainCardToggles[cardId];
        if (pressed)
        {
            // 「打出时暂停」与「不打出该卡牌」不再互斥；只有「至少打出 x 次」与「不打出该卡牌」互斥。
            if (retainOption == 1 && toggles.RequireMinPlays.ButtonPressed)
                toggles.RequireMinPlays.SetPressedNoSignal(false);
            else if (retainOption == 2 && toggles.NeverPlay.ButtonPressed)
                toggles.NeverPlay.SetPressedNoSignal(false);
        }
        RefreshRetainCardsNeverPlayAllState();
        PublishRetainCardRandomness();
    }

    private void OnRetainCardsNeverPlayAllToggled(bool pressed)
    {
        if (_refreshing)
            return;
        _refreshing = true;
        try
        {
            foreach ((CheckButton _, CheckButton neverPlay, CheckButton requireMinPlays, SpinBox _) in _retainCardToggles.Values)
            {
                if (pressed)
                {
                    requireMinPlays.SetPressedNoSignal(false);
                    neverPlay.SetPressedNoSignal(true);
                }
                else
                {
                    neverPlay.SetPressedNoSignal(false);
                }
            }
        }
        finally
        {
            _refreshing = false;
        }
        PublishRetainCardRandomness();
    }

    private void RefreshRetainCardsNeverPlayAllState()
    {
        if (_refreshing)
            return;
        bool all = _retainCardToggles.Count > 0
            && _retainCardToggles.Values.All(toggles => toggles.NeverPlay.ButtonPressed);
        _retainCardsNeverPlayAll.SetPressedNoSignal(all);
    }

    private void PublishRetainCardRandomness()
    {
        if (_refreshing)
            return;
        List<RetainCardRandomnessRule> rules = [];
        foreach ((string cardId, (CheckButton pauseOnChoice, CheckButton neverPlay, CheckButton requireMinPlays, SpinBox minPlaysInput)) in _retainCardToggles)
        {
            bool pause = pauseOnChoice.ButtonPressed;
            bool never = neverPlay.ButtonPressed;
            bool require = requireMinPlays.ButtonPressed;
            int minPlays = Math.Clamp(
                (int)Math.Round(minPlaysInput.Value),
                RetainCardRandomnessPolicy.MinimumMinPlays,
                RetainCardRandomnessPolicy.MaximumMinPlays);
            if (pause || never || require || minPlays != RetainCardRandomnessPolicy.MinimumMinPlays)
                rules.Add(new RetainCardRandomnessRule(cardId, pause, never, require && !never, minPlays));
        }
        RetainCardRandomnessRulesChanged?.Invoke(RetainCardRandomnessPolicy.Normalize(rules));
    }

    public void Refresh(bool disabled)
    {
        _refreshing = true;
        _disabled = disabled;
        try
        {
            SolverSettingsData settings = SolverSettings.Current;
            _ignoreLongTermRewards.Disabled = disabled;
            _ignoreLongTermRewards.ButtonPressed = settings.IgnoreLongTermRewards;
            _limitBrightestFlame.Disabled = disabled;
            _limitBrightestFlame.SetPressedNoSignal(settings.BrightestFlameMaxHpLossLimit.HasValue);
            _brightestFlameLimit.Editable = !disabled && settings.BrightestFlameMaxHpLossLimit.HasValue;
            if (!_brightestFlameLimit.GetLineEdit().HasFocus())
                _brightestFlameLimit.SetValueNoSignal(settings.BrightestFlameMaxHpLossLimit ?? 2);
            foreach ((string cardId, (CheckButton pauseOnChoice, CheckButton neverPlay, CheckButton requireMinPlays, SpinBox minPlaysInput)) in _retainCardToggles)
            {
                pauseOnChoice.Disabled = disabled;
                neverPlay.Disabled = disabled;
                requireMinPlays.Disabled = disabled;
                minPlaysInput.Editable = !disabled;
                pauseOnChoice.SetPressedNoSignal(RetainCardRandomnessPolicy.PauseOnChoice(
                    settings.RetainCardRandomnessRules, cardId));
                neverPlay.SetPressedNoSignal(RetainCardRandomnessPolicy.NeverPlay(
                    settings.RetainCardRandomnessRules, cardId));
                requireMinPlays.SetPressedNoSignal(RetainCardRandomnessPolicy.RequireMinPlays(
                    settings.RetainCardRandomnessRules, cardId));
                if (!minPlaysInput.GetLineEdit().HasFocus())
                {
                    minPlaysInput.SetValueNoSignal(RetainCardRandomnessPolicy.MinPlays(
                        settings.RetainCardRandomnessRules, cardId));
                }
            }
            _retainCardsNeverPlayAll.Disabled = disabled;
            _retainCardsNeverPlayAll.SetPressedNoSignal(
                _retainCardToggles.Count > 0
                && _retainCardToggles.Values.All(toggles => toggles.NeverPlay.ButtonPressed));
            // 总开关打开时下面每一项都不生效，所以灰掉：不是为了拦住输入，是让「填了没用」看得见。
            bool budgetsUsable = !disabled && !settings.IgnoreLongTermRewards;
            foreach ((GrowthSource source, SpinBox input) in _budgets)
            {
                input.Editable = budgetsUsable;
                if (!input.GetLineEdit().HasFocus())
                    input.SetValueNoSignal(settings.GrowthBudgets.Get(source));
            }
            foreach ((GrowthSourceHandle source, SpinBox input) in _extraBudgets)
            {
                input.Editable = budgetsUsable;
                if (!input.GetLineEdit().HasFocus())
                    input.SetValueNoSignal(settings.GrowthBudgets.Get(source));
            }
        }
        finally { _refreshing = false; }
    }

    public bool CommitPending()
    {
        if (_refreshing || _disabled)
            return true;
        if (_brightestFlameLimit.Editable)
            _brightestFlameLimit.Apply();
        foreach (SpinBox input in _budgets.Values)
        {
            if (input.Editable)
                input.Apply();
        }
        foreach ((_, SpinBox input) in _extraBudgets)
        {
            if (input.Editable)
                input.Apply();
        }
        foreach ((_, (_, _, _, SpinBox minPlaysInput)) in _retainCardToggles)
        {
            if (minPlaysInput.Editable)
                minPlaysInput.Apply();
        }
        if (IsInsideTree()
            && GetViewport()?.GuiGetFocusOwner() is LineEdit focused
            && IsAncestorOf(focused))
        {
            focused.ReleaseFocus();
        }
        return true;
    }

    public override void _Input(InputEvent inputEvent)
    {
        if (IsVisibleInTree() && inputEvent is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click
            && GetViewport().GuiGetFocusOwner() is LineEdit focused && IsAncestorOf(focused)
            && !new Rect2(Vector2.Zero, focused.Size).HasPoint(focused.GetGlobalTransformWithCanvas().AffineInverse() * click.Position))
            focused.ReleaseFocus();
    }

    internal bool ExerciseOutsideClickForTesting()
    {
        SpinBox input = _budgets[GrowthSource.GeneticAlgorithm];
        LineEdit edit = input.GetLineEdit();
        edit.GrabFocus();
        edit.Text = "7";
        using InputEventMouseButton click = new() { Pressed = true, ButtonIndex = MouseButton.Left, Position = new Vector2(-1, -1) };
        _Input(click);
        return !edit.HasFocus() && input.Value == 7 && SolverSettings.Current.GrowthBudgets.GeneticAlgorithm == 7;
    }

    private void PublishFlameLimit()
    {
        if (_refreshing) return;
        BrightestFlameLimitChanged?.Invoke(_limitBrightestFlame.ButtonPressed
            ? checked((int)_brightestFlameLimit.Value) : null);
    }

    private void Publish()
    {
        if (_refreshing)
            return;
        GrowthValues budgets = default;
        foreach ((GrowthSource source, SpinBox input) in _budgets)
            budgets = budgets.With(source, checked((int)input.Value));
        foreach ((GrowthSourceHandle source, SpinBox input) in _extraBudgets)
            budgets = budgets.With(source, checked((int)input.Value));
        // 侧栏只认得已登记的来源；玩家临时停用某个 mod 期间，设置文件里它那份额度原样留着。
        budgets = budgets with { Extras = SolverSettings.Current.GrowthBudgets.Extras.MergeUnregistered(budgets.Extras) };
        PolicyChanged?.Invoke(budgets);
    }

    internal bool SettingsConfiguredForTesting
        => _budgets.All(pair => (int)pair.Value.Value == SolverSettings.Current.GrowthBudgets.Get(pair.Key))
            && _extraBudgets.All(row => (int)row.Input.Value == SolverSettings.Current.GrowthBudgets.Get(row.Source)
                && row.Input.Editable == (!SolverSettings.Current.IgnoreLongTermRewards && !_disabled))
            && _ignoreLongTermRewards.ButtonPressed == SolverSettings.Current.IgnoreLongTermRewards
            && _budgets.Values.All(input =>
                input.Editable == (!SolverSettings.Current.IgnoreLongTermRewards && !_disabled))
            && _retainCardToggles.All(pair =>
                pair.Value.PauseOnChoice.ButtonPressed == RetainCardRandomnessPolicy.PauseOnChoice(
                    SolverSettings.Current.RetainCardRandomnessRules, pair.Key)
                && pair.Value.NeverPlay.ButtonPressed == RetainCardRandomnessPolicy.NeverPlay(
                    SolverSettings.Current.RetainCardRandomnessRules, pair.Key)
                && pair.Value.RequireMinPlays.ButtonPressed == RetainCardRandomnessPolicy.RequireMinPlays(
                    SolverSettings.Current.RetainCardRandomnessRules, pair.Key)
                && (int)pair.Value.MinPlays.Value == RetainCardRandomnessPolicy.MinPlays(
                    SolverSettings.Current.RetainCardRandomnessRules, pair.Key)
                && pair.Value.PauseOnChoice.Disabled == _disabled
                && pair.Value.NeverPlay.Disabled == _disabled
                && pair.Value.RequireMinPlays.Disabled == _disabled
                && pair.Value.MinPlays.Editable == !_disabled)
            && _retainCardsNeverPlayAll.Disabled == _disabled
            && _retainCardsNeverPlayAll.ButtonPressed == (_retainCardToggles.Count > 0
                && _retainCardToggles.Values.All(toggles => toggles.NeverPlay.ButtonPressed));

    internal IReadOnlyList<(GrowthSourceHandle Source, SpinBox Input)> ThirdPartyRowsForTesting => _extraBudgets;

    /// <summary>点一下总开关，返回它发出去的新值。</summary>
    internal bool ToggleIgnoreLongTermRewardsForTesting()
    {
        _ignoreLongTermRewards.ButtonPressed = !_ignoreLongTermRewards.ButtonPressed;
        return _ignoreLongTermRewards.ButtonPressed;
    }
}

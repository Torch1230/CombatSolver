using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Godot;
using System.Reflection;

namespace CombatSolver;

internal sealed class SolverDisplayNames
{
    private static string? _canonicalCardLanguage;
    private static IReadOnlyDictionary<string, CardTitle>? _canonicalCardNames;
    private static string? _canonicalMonsterLanguage;
    private static IReadOnlyDictionary<string, string>? _canonicalMonsterNames;
    private static string? _pendingWarmupLanguage;
    private static CardModel[]? _pendingWarmupCards;
    private static int _pendingWarmupIndex;
    private static Dictionary<string, CardTitle>? _pendingWarmupCardNames;

    private readonly IReadOnlyDictionary<string, CardTitle> _canonicalCards;
    private readonly Dictionary<(string Id, int Upgrade), string> _combatCards;
    private readonly Dictionary<string, string> _potions;
    private readonly Dictionary<string, string> _relics;
    private readonly bool _english;
    private readonly IReadOnlyDictionary<string, string> _monsters;
    private readonly Dictionary<uint, string> _creatures;
    private readonly Dictionary<string, int> _slotOrder;
    private readonly bool _positioned;
    private static readonly PropertyInfo EncounterSlotsProperty = typeof(NCombatRoom).GetProperty(
        "EncounterSlots", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

    private SolverDisplayNames(
        IReadOnlyDictionary<string, CardTitle> canonicalCards,
        Dictionary<(string Id, int Upgrade), string> combatCards,
        Dictionary<string, string> potions,
        Dictionary<string, string> relics,
        IReadOnlyDictionary<string, string> monsters,
        Dictionary<uint, string> creatures,
        Dictionary<string, int> slotOrder,
        bool positioned,
        bool english)
    {
        _canonicalCards = canonicalCards;
        _combatCards = combatCards;
        _potions = potions;
        _relics = relics;
        _english = english;
        _monsters = monsters;
        _creatures = creatures;
        _slotOrder = slotOrder;
        _positioned = positioned;
    }

    /// <summary>
    /// Incrementally warms canonical monster and card display names on idle main-thread frames
    /// (e.g. main menu / map) so the first combat never stalls formatting all ~600 cards at once.
    /// Runs strictly on the main thread because <c>LocManager.SmartFormat</c> is not thread-safe.
    /// </summary>
    internal static void WarmUpNextBatch(int maxCards = 32)
    {
        NGame? game = NGame.Instance;
        if (game == null || (game.MainMenu == null && !RunManager.Instance.IsInProgress))
            return;
        string? language = LocManager.Instance?.Language;
        if (string.IsNullOrEmpty(language))
            return;

        if (_canonicalMonsterNames == null
            || !string.Equals(_canonicalMonsterLanguage, language, StringComparison.Ordinal))
        {
            _ = CanonicalMonsterNames(language);
            return;
        }

        if (_canonicalCardNames != null
            && string.Equals(_canonicalCardLanguage, language, StringComparison.Ordinal))
        {
            return;
        }

        if (_pendingWarmupCards == null
            || _pendingWarmupCardNames == null
            || !string.Equals(_pendingWarmupLanguage, language, StringComparison.Ordinal))
        {
            _pendingWarmupLanguage = language;
            _pendingWarmupCards = ModelDb.AllCards.ToArray();
            _pendingWarmupIndex = 0;
            _pendingWarmupCardNames = new Dictionary<string, CardTitle>(_pendingWarmupCards.Length, StringComparer.Ordinal);
        }

        int end = Math.Min(_pendingWarmupIndex + maxCards, _pendingWarmupCards.Length);
        for (int i = _pendingWarmupIndex; i < end; i++)
            CaptureCanonicalTitle(_pendingWarmupCardNames, _pendingWarmupCards[i]);
        _pendingWarmupIndex = end;

        if (_pendingWarmupIndex >= _pendingWarmupCards.Length)
        {
            _canonicalCardNames = _pendingWarmupCardNames;
            _canonicalCardLanguage = language;
            _pendingWarmupCards = null;
            _pendingWarmupCardNames = null;
            _pendingWarmupLanguage = null;
            _pendingWarmupIndex = 0;
        }
    }

    public static SolverDisplayNames Capture(CombatState state)
    {
        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("找不到本地玩家。");
        PlayerCombatState combat = player.PlayerCombatState
            ?? throw new InvalidOperationException("找不到玩家战斗状态。");
        IEnumerable<CardModel> cards = combat.Hand.Cards
            .Concat(combat.DrawPile.Cards)
            .Concat(combat.DiscardPile.Cards)
            .Concat(combat.ExhaustPile.Cards)
            .Concat(combat.PlayPile.Cards);
        string language = LocManager.Instance.Language;
        IReadOnlyDictionary<string, CardTitle> canonicalCards = CanonicalCardNames(language);
        Dictionary<(string Id, int Upgrade), string> combatCards = [];
        foreach (CardModel card in cards)
        {
            // Live titles can carry instance state, such as Wither's displayed level.
            if (card.GetType().Assembly == typeof(CardModel).Assembly)
                combatCards[(card.Id.Entry, card.CurrentUpgradeLevel)] = card.Title;
        }

        IReadOnlyDictionary<string, string> monsterNames = CanonicalMonsterNames(language);
        Dictionary<uint, string> creatureNames = [];
        NCombatRoom? room = NCombatRoom.Instance;
        Control? slots = room == null ? null : (Control?)EncounterSlotsProperty.GetValue(room);
        Dictionary<string, int> slotOrder = [];
        IReadOnlyList<string> encounterSlots = state.Encounter?.Slots ?? [];
        // 只声明在原生场景里的槽位（如 GremlinMercNormal 的 merc/sneaky/fat）不在模型
        // Encounter.Slots 中；没有模型槽位时按场景 Marker 的横坐标冻结顺序。
        IEnumerable<string> orderedSlots = slots == null ? encounterSlots
            : encounterSlots.Count > 0
                ? encounterSlots.OrderBy(slot => slots.GetNode<Marker2D>(slot).GlobalPosition.X)
                : slots.FindChildren("*", nameof(Marker2D), recursive: true, owned: false)
                    .OfType<Marker2D>()
                    .OrderBy(marker => marker.GlobalPosition.X)
                    .Select(marker => marker.Name.ToString());
        foreach (string slot in orderedSlots) slotOrder.TryAdd(slot, slotOrder.Count);
        Dictionary<string, int> enemyTypeCounts = state.Enemies
            .GroupBy(creature => CaptureCreatureBaseName(creature, monsterNames), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        Dictionary<string, int> enemyTypeNumbers = new(StringComparer.Ordinal);
        foreach (Creature creature in state.Creatures.OrderBy(creature => NCombatRoom.Instance?.GetCreatureNode(creature)?.GlobalPosition.X ?? 0))
        {
            if (creature.CombatId is not uint combatId)
                continue;
            string baseName = CaptureCreatureBaseName(creature, monsterNames);
            if (creature.Side == CombatSide.Enemy
                && enemyTypeCounts.GetValueOrDefault(baseName) > 1)
            {
                string typeKey = baseName;
                int number = enemyTypeNumbers.GetValueOrDefault(typeKey) + 1;
                enemyTypeNumbers[typeKey] = number;
                bool positioned = NCombatRoom.Instance?.GetCreatureNode(creature) != null;
                string position = positioned
                    ? LocManager.Instance.Language is "zhs" or "zht" ? $"左起{number}" : $"#{number} from left"
                    : $"#{number}";
                creatureNames[combatId] = $"{baseName}（{position}）";
            }
            else
            {
                creatureNames[combatId] = baseName;
            }
        }
        // A player can legally hold more than one potion of the same model. Display names are
        // type-scoped, while planning and deployment continue to distinguish the actual slots.
        Dictionary<string, string> potionNames = new(StringComparer.Ordinal);
        foreach (PotionModel potion in player.Potions)
            potionNames.TryAdd(potion.Id.Entry, potion.Title.GetFormattedText());
        Dictionary<string, string> relicNames = new(StringComparer.Ordinal);
        foreach (RelicModel relic in player.Relics)
            relicNames.TryAdd(relic.Id.Entry, relic.Title.GetFormattedText());
        return new SolverDisplayNames(canonicalCards, combatCards, potionNames, relicNames, monsterNames, creatureNames,
            slotOrder, room != null,
            language is not ("zhs" or "zht"));
    }

    public string Card(CardModel card)
        => Card(card.Id.Entry, card.CurrentUpgradeLevel);

    public string Card(string cardId, int upgradeLevel = 0)
    {
        (string Id, int Upgrade) key = (cardId, upgradeLevel);
        if (_combatCards.TryGetValue(key, out string? combatTitle))
            return combatTitle;
        return _canonicalCards.TryGetValue(cardId, out CardTitle title) ? title.Format(upgradeLevel) : cardId;
    }

    private static IReadOnlyDictionary<string, string> CanonicalMonsterNames(string language)
    {
        if (_canonicalMonsterNames == null
            || !string.Equals(_canonicalMonsterLanguage, language, StringComparison.Ordinal))
        {
            Dictionary<string, string> monsterNames = new(StringComparer.Ordinal);
            foreach (MonsterModel monster in ModelDb.Monsters)
                monsterNames.TryAdd(monster.Id.Entry, monster.Title.GetFormattedText());
            _canonicalMonsterNames = monsterNames;
            _canonicalMonsterLanguage = language;
        }
        return _canonicalMonsterNames;
    }

    private static IReadOnlyDictionary<string, CardTitle> CanonicalCardNames(string language)
    {
        if (_canonicalCardNames == null || !string.Equals(_canonicalCardLanguage, language, StringComparison.Ordinal))
        {
            Dictionary<string, CardTitle> names;
            if (_pendingWarmupCards != null
                && _pendingWarmupCardNames != null
                && string.Equals(_pendingWarmupLanguage, language, StringComparison.Ordinal))
            {
                names = _pendingWarmupCardNames;
                for (int i = _pendingWarmupIndex; i < _pendingWarmupCards.Length; i++)
                    CaptureCanonicalTitle(names, _pendingWarmupCards[i]);
                _pendingWarmupCards = null;
                _pendingWarmupCardNames = null;
                _pendingWarmupLanguage = null;
                _pendingWarmupIndex = 0;
            }
            else
            {
                names = new(StringComparer.Ordinal);
                foreach (CardModel canonical in ModelDb.AllCards)
                    CaptureCanonicalTitle(names, canonical);
            }
            _canonicalCardNames = names;
            _canonicalCardLanguage = language;
        }

        return _canonicalCardNames;
    }

    // CardModel.Title uses a single '+' or a numbered suffix. Freeze the localized
    // stem once so displaying a level never executes a card's upgrade effects.
    internal readonly record struct CardTitle(string Stem, int MaxLevel, Func<int, string>? CustomTitle = null)
    {
        private readonly string? _upgraded = MaxLevel == 1 ? Stem + "+" : null;

        internal string Format(int level)
        {
            if (level <= 0 || MaxLevel == 0)
                return Stem;
            return _upgraded ?? CustomTitle?.Invoke(level) ?? $"{Stem}+{level}";
        }
    }

    internal static void CaptureCanonicalTitle(Dictionary<string, CardTitle> names, CardModel card)
    {
        if (card.GetType().Assembly != typeof(CardModel).Assembly)
            return;
        Func<int, string>? custom = card is DingyDagger
            ? DingyDaggerDisplayNames.Capture().Format : null;
        names.TryAdd(card.Id.Entry, new CardTitle(card.Title, card.MaxUpgradeLevel, custom));
    }

    internal static string LocalizedCardTitle(string id, int level, string original)
    {
        return CanonicalCardNames(LocManager.Instance.Language).TryGetValue(id, out CardTitle title)
            ? title.Format(level) : original;
    }

    public string Potion(PotionModel potion)
        => _potions.GetValueOrDefault(potion.Id.Entry, potion.Id.Entry);

    public string Potion(string potionId)
        => _potions.GetValueOrDefault(potionId, potionId);

    public string Relic(string relicId)
        => _relics.GetValueOrDefault(relicId, relicId);

    public string Monster(string monsterId)
        => _monsters.GetValueOrDefault(monsterId, monsterId);

    public string Creature(Creature? creature) => Creature(creature, null);

    public string Creature(Creature? creature, IReadOnlyList<Creature>? knownEnemies)
    {
        if (creature is null)
            return string.Empty;
        string fallback = creature.Monster?.Id.Entry is { } monsterId
            ? Monster(monsterId)
            : creature.Player?.Character?.Id.Entry ?? "玩家";
        if (creature.CombatId is uint id && _creatures.TryGetValue(id, out string? captured))
            return captured;
        if (knownEnemies == null || creature.Side != CombatSide.Enemy)
            return fallback;
        // Slot ranks are frozen from the native scene. Unslotted encounters use
        // insertion order, as native PositionEnemies does. KnownEnemies retains
        // dead participants so the labels stay stable through the route. A predicted
        // summon may carry a scene-only slot beyond the frozen ranks; it keeps the
        // roster insertion order after known slots instead of failing the name read.
        var peers = knownEnemies.Where(enemy => CaptureCreatureBaseName(enemy, _monsters) == fallback)
            .OrderBy(enemy => enemy.SlotName is { } slot
                ? _slotOrder.GetValueOrDefault(slot, int.MaxValue)
                : 0).ToArray();
        int index = Array.FindIndex(peers, enemy => enemy.CombatId == creature.CombatId);
        if (index < 0) throw new InvalidOperationException("生成敌人缺少所属预测阵容，无法确定显示位置。");
        string position = _positioned
            ? _english ? $"#{index + 1} from left" : $"左起{index + 1}"
            : $"#{index + 1}";
        return $"{fallback}（{position}）";
    }

    private static string CreatureTypeKey(Creature creature)
        => creature.Monster?.Id.Entry ?? creature.Player?.Character?.Id.Entry ?? "PLAYER";

    private static string CaptureCreatureBaseName(
        Creature creature,
        IReadOnlyDictionary<string, string> monsterNames)
        => creature.Monster?.Id.Entry is { } monsterId
            ? monsterNames.GetValueOrDefault(monsterId, monsterId)
            : creature.Name;

    internal static SolverDisplayNames CreateEmptyForTest() => new(
        canonicalCards: new Dictionary<string, CardTitle>
        {
            ["DINGY_DAGGER"] = new("Dingy Dagger", int.MaxValue,
                new DingyDaggerDisplayNames("Dingy Dagger", "Fine Dagger", "Pristine Dagger").Format),
        },
        combatCards: new Dictionary<(string Id, int Upgrade), string>(),
        potions: new Dictionary<string, string>(StringComparer.Ordinal),
        relics: new Dictionary<string, string>(StringComparer.Ordinal),
        monsters: new Dictionary<string, string>(StringComparer.Ordinal),
        creatures: new Dictionary<uint, string>(),
        slotOrder: new Dictionary<string, int>(StringComparer.Ordinal),
        positioned: false,
        english: true);
}

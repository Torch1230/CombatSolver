using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

/// <summary>Default carry values and player-configured consumption thresholds.</summary>
internal static class PotionValuationRegistry
{
    internal static bool HasZeroCarryValue(HotCustomPotionId id, PotionRarity rarity)
        => id == HotCustomPotionId.PotionShapedRock || rarity == PotionRarity.Token;

    internal static int DefaultCarryHp(HotCustomPotionId id, int rootMaxHp)
        => id switch
        {
            HotCustomPotionId.None => PotionHpThresholds.DefaultStandard,
            HotCustomPotionId.Ambergris => PotionHpThresholds.DefaultAmbergrisCost(rootMaxHp),
            HotCustomPotionId.BloodPotion => Math.Max(12, rootMaxHp / 5 + 2),
            _ => HotPotionCatalog.Get(id).BaseStrategicHpCost,
        };

    internal static bool IsCombatUsable(PotionModel potion)
        => IsCombatUsable(potion.Id.Entry);

    internal static bool IsCombatUsable(string? potionEntry)
    {
        if (string.IsNullOrEmpty(potionEntry))
            return false;
        HotCustomPotionId id = HotPotionCatalog.FindByEntry(potionEntry);
        return id != HotCustomPotionId.None && HotPotionCatalog.Get(id).IsCombatUsable;
    }

    internal static int DefaultStrategicHpCost(
        PotionModel potion,
        bool renewablePotionShapedRock = false,
        int playerMaxHp = 0)
    {
        HotCustomPotionId id = HotPotionCatalog.FindByEntry(potion.Id.Entry);
        return HasZeroCarryValue(id, potion.Rarity)
            ? 0 : DefaultCarryHp(id, playerMaxHp);
    }

    internal static int StrategicHpCost(
        PotionModel potion,
        bool renewablePotionShapedRock = false,
        PotionHpThresholds? thresholds = null,
        int playerMaxHp = 0)
    {
        if (HasZeroCarryValue(HotPotionCatalog.FindByEntry(potion.Id.Entry), potion.Rarity))
            return 0;

        PotionHpThresholds effective = thresholds ?? PotionHpThresholds.Default;
        if (effective.TryGetOverride(potion.Id.Entry, out int overrideHp))
            return overrideHp;
        return DefaultStrategicHpCost(potion, renewablePotionShapedRock, playerMaxHp);
    }
}

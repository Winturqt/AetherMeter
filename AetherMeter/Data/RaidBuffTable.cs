using System;
using System.Collections.Generic;

namespace AetherMeter.Data;

public readonly record struct RaidBuffInfo(
    string Name,
    double DamageBonus,
    double CritRateBonus,
    double DirectHitRateBonus,
    bool IsSingleTarget,
    bool IsEnemyDebuff)
{
    // Default level 100 baseline before enough unbuffed hits are observed.
    public const double DefaultCritRate = 0.25d;
    public const double DefaultCritExtraDamage = 0.60d;
    public const double DefaultDhRate = 0.25d;
    private const double DhExtraDamage = 0.25d;

    /// <summary>
    /// Computes the true multiplicative expected damage multiplier for this buff
    /// using the player's self-calibrated unbuffed Crit/DH rates, accounting for
    /// FFXIV Patch 6.2+ guaranteed Auto-Crit and Auto-Direct Hit scaling.
    /// </summary>
    public double GetMultiplier(
        double? damageBonusOverride = null,
        double baseCritRate = DefaultCritRate,
        double baseCritExtraDamage = DefaultCritExtraDamage,
        double baseDhRate = DefaultDhRate,
        bool isAutoCrit = false,
        bool isAutoDh = false)
    {
        var dmgBonus = damageBonusOverride ?? this.DamageBonus;

        double critMult = 1d;
        if (this.CritRateBonus > 0d)
        {
            critMult = isAutoCrit
                ? 1d + (this.CritRateBonus * baseCritExtraDamage)
                : (1d + (Math.Min(1d, baseCritRate + this.CritRateBonus) * baseCritExtraDamage)) / (1d + (baseCritRate * baseCritExtraDamage));
        }

        double dhMult = 1d;
        if (this.DirectHitRateBonus > 0d)
        {
            dhMult = isAutoDh
                ? 1d + (this.DirectHitRateBonus * DhExtraDamage)
                : (1d + (Math.Min(1d, baseDhRate + this.DirectHitRateBonus) * DhExtraDamage)) / (1d + (baseDhRate * DhExtraDamage));
        }

        return (1d + dmgBonus) * critMult * dhMult;
    }
}

public static class RaidBuffTable
{
    public static readonly Dictionary<uint, RaidBuffInfo> PlayerBuffs = new()
    {
        // Single-target padding buffs (excluded from aDPS & rDPS, credited to buffer in rDPS)
        [1821] = new("Standard Finish",   0.05, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [2105] = new("Standard Finish",   0.05, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [1825] = new("Devilment",         0.00, 0.20, 0.20, IsSingleTarget: true, IsEnemyDebuff: false),
        [3887] = new("The Balance",       0.06, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [1882] = new("The Balance",       0.06, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [3889] = new("The Spear",         0.06, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [1885] = new("The Spear",         0.06, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),
        [1454] = new("Left Eye",          0.05, 0.00, 0.00, IsSingleTarget: true, IsEnemyDebuff: false),

        // Party-wide raid buffs (kept in aDPS, redistributed to buff owner in rDPS)
        [1822] = new("Technical Finish",  0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [1878] = new("Divination",        0.06, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [786]  = new("Battle Litany",     0.00, 0.10, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [141]  = new("Battle Voice",      0.00, 0.00, 0.20, IsSingleTarget: false, IsEnemyDebuff: false),
        [2964] = new("Radiant Finale",    0.06, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2722] = new("Radiant Finale",    0.06, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2216] = new("Wanderer's Minuet", 0.00, 0.02, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2217] = new("Mage's Ballad",     0.01, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2218] = new("Army's Paeon",      0.00, 0.00, 0.03, IsSingleTarget: false, IsEnemyDebuff: false),
        [1185] = new("Brotherhood",       0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [1297] = new("Embolden",          0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2703] = new("Searing Light",     0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [2599] = new("Arcane Circle",     0.03, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
        [3685] = new("Starry Muse",       0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: false),
    };

    public static readonly Dictionary<uint, RaidBuffInfo> EnemyDebuffs = new()
    {
        [1221] = new("Chain Stratagem",   0.00, 0.10, 0.00, IsSingleTarget: false, IsEnemyDebuff: true),
        [3849] = new("Dokumori",          0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: true),
        [638]  = new("Vulnerability Up",  0.05, 0.00, 0.00, IsSingleTarget: false, IsEnemyDebuff: true),
    };

    // Player statuses that guarantee Auto-Crit / Auto-DH on the next weaponskill/spell.
    public static readonly HashSet<uint> AutoCritStatuses = [116, 851, 1177]; // Life Surge, Reassembled, Inner Release
    public static readonly HashSet<uint> AutoDhStatuses = [851, 1177];        // Reassembled, Inner Release

    // Actions that are inherently guaranteed Auto-Crit (and optionally Auto-DH).
    public static readonly HashSet<string> AutoCritActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Inner Chaos",
        "Chaotic Cyclone",
        "Primal Rend",
        "Primal Ruination",
        "Midare Setsugekka",
        "Kaeshi: Setsugekka",
        "Ogi Namikiri",
        "Kaeshi: Namikiri",
        "Tendo Setsugekka",
        "Tendo Kaeshi Setsugekka",
        "Starfall Dance",
        "Hammer Stamp",
        "Hammer Brush",
        "Polishing Hammer",
        "Bootshine",
        "Leaping Opo",
    };

    public static readonly HashSet<string> AutoDhActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Inner Chaos",
        "Chaotic Cyclone",
        "Primal Rend",
        "Primal Ruination",
        "Starfall Dance",
        "Hammer Stamp",
        "Hammer Brush",
        "Polishing Hammer",
    };

    public static double ResolveMultiplier(
        uint statusId,
        ushort statusParam,
        RaidBuffInfo info,
        JobRole targetRole,
        double baseCritRate = RaidBuffInfo.DefaultCritRate,
        double baseCritExtraDamage = RaidBuffInfo.DefaultCritExtraDamage,
        double baseDhRate = RaidBuffInfo.DefaultDhRate,
        bool isAutoCrit = false,
        bool isAutoDh = false)
    {
        // Radiant Finale scales by coda count stored in status.Param (1 = 2%, 2 = 4%, 3 = 6%).
        if (statusId is 2964 or 2722)
        {
            var codas = Math.Clamp((int)statusParam, 1, 3);
            return info.GetMultiplier(codas * 0.02d, baseCritRate, baseCritExtraDamage, baseDhRate, isAutoCrit, isAutoDh);
        }

        // The Balance: +6% for Tank/Melee DPS, +3% for Healer/Ranged/Caster.
        if (statusId is 3887 or 1882)
        {
            var isMeleeOrTank = targetRole is JobRole.Tank or JobRole.MeleeDps;
            return info.GetMultiplier(isMeleeOrTank ? 0.06d : 0.03d, baseCritRate, baseCritExtraDamage, baseDhRate, isAutoCrit, isAutoDh);
        }

        // The Spear: +6% for Healer/Ranged/Caster, +3% for Tank/Melee DPS.
        if (statusId is 3889 or 1885)
        {
            var isRangedOrHealer = targetRole is JobRole.Healer or JobRole.PhysicalRanged or JobRole.MagicalRanged;
            return info.GetMultiplier(isRangedOrHealer ? 0.06d : 0.03d, baseCritRate, baseCritExtraDamage, baseDhRate, isAutoCrit, isAutoDh);
        }

        return info.GetMultiplier(null, baseCritRate, baseCritExtraDamage, baseDhRate, isAutoCrit, isAutoDh);
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;

namespace AetherMeter.Data;

public enum JobRole
{
    Tank,
    Healer,
    MeleeDps,
    PhysicalRanged,
    MagicalRanged,
    Other,
}

public readonly record struct JobInfo(string Abbreviation, string Name, uint IconId, JobRole Role, Vector4 Color);

public static class JobMeta
{
    private static readonly JobInfo UnknownJob = new(
        "???",
        "Unknown",
        62143,
        JobRole.Other,
        new Vector4(0.45f, 0.48f, 0.55f, 1f));

    private static readonly Dictionary<string, JobInfo> Jobs = new(StringComparer.OrdinalIgnoreCase)
    {
        // Tanks
        ["PLD"] = new("PLD", "Paladin",       62119, JobRole.Tank, Hex(0xA8D2E6)),
        ["GLA"] = new("GLA", "Gladiator",     62101, JobRole.Tank, Hex(0xA8D2E6)),
        ["WAR"] = new("WAR", "Warrior",       62121, JobRole.Tank, Hex(0xCF2621)),
        ["MRD"] = new("MRD", "Marauder",      62103, JobRole.Tank, Hex(0xCF2621)),
        ["DRK"] = new("DRK", "Dark Knight",   62132, JobRole.Tank, Hex(0xD126CC)),
        ["GNB"] = new("GNB", "Gunbreaker",    62137, JobRole.Tank, Hex(0x796D30)),

        // Healers
        ["WHM"] = new("WHM", "White Mage",    62124, JobRole.Healer, Hex(0xFFF0DC)),
        ["CNJ"] = new("CNJ", "Conjurer",      62106, JobRole.Healer, Hex(0xFFF0DC)),
        ["SCH"] = new("SCH", "Scholar",       62128, JobRole.Healer, Hex(0x8657FF)),
        ["AST"] = new("AST", "Astrologian",   62133, JobRole.Healer, Hex(0xFFE74A)),
        ["SGE"] = new("SGE", "Sage",          62140, JobRole.Healer, Hex(0x80A0F0)),

        // Melee DPS
        ["MNK"] = new("MNK", "Monk",          62120, JobRole.MeleeDps, Hex(0xD69C00)),
        ["PGL"] = new("PGL", "Pugilist",      62102, JobRole.MeleeDps, Hex(0xD69C00)),
        ["DRG"] = new("DRG", "Dragoon",       62122, JobRole.MeleeDps, Hex(0x4164CD)),
        ["LNC"] = new("LNC", "Lancer",        62104, JobRole.MeleeDps, Hex(0x4164CD)),
        ["NIN"] = new("NIN", "Ninja",         62130, JobRole.MeleeDps, Hex(0xAF1964)),
        ["ROG"] = new("ROG", "Rogue",         62129, JobRole.MeleeDps, Hex(0xAF1964)),
        ["SAM"] = new("SAM", "Samurai",       62134, JobRole.MeleeDps, Hex(0xE46D04)),
        ["RPR"] = new("RPR", "Reaper",        62139, JobRole.MeleeDps, Hex(0x965A90)),
        ["VPR"] = new("VPR", "Viper",         62141, JobRole.MeleeDps, Hex(0x108210)),

        // Physical Ranged DPS
        ["BRD"] = new("BRD", "Bard",          62123, JobRole.PhysicalRanged, Hex(0x91BA5E)),
        ["ARC"] = new("ARC", "Archer",        62105, JobRole.PhysicalRanged, Hex(0x91BA5E)),
        ["MCH"] = new("MCH", "Machinist",     62131, JobRole.PhysicalRanged, Hex(0x6EE1D6)),
        ["DNC"] = new("DNC", "Dancer",        62138, JobRole.PhysicalRanged, Hex(0xE2B0AF)),

        // Magical Ranged DPS
        ["BLM"] = new("BLM", "Black Mage",    62125, JobRole.MagicalRanged, Hex(0xA579D6)),
        ["THM"] = new("THM", "Thaumaturge",   62107, JobRole.MagicalRanged, Hex(0xA579D6)),
        ["SMN"] = new("SMN", "Summoner",      62127, JobRole.MagicalRanged, Hex(0x2D9B78)),
        ["ACN"] = new("ACN", "Arcanist",      62126, JobRole.MagicalRanged, Hex(0x2D9B78)),
        ["RDM"] = new("RDM", "Red Mage",      62135, JobRole.MagicalRanged, Hex(0xE87B7B)),
        ["PCT"] = new("PCT", "Pictomancer",   62142, JobRole.MagicalRanged, Hex(0xFC92E1)),
        ["BLU"] = new("BLU", "Blue Mage",     62136, JobRole.MagicalRanged, Hex(0x2459FF)),
        ["BST"] = new("BST", "Beastmaster",   62143, JobRole.MeleeDps,      Hex(0xC97A3B)),
    };

    public static JobInfo Get(string? jobAbbreviation)
    {
        if (string.IsNullOrWhiteSpace(jobAbbreviation))
        {
            return UnknownJob;
        }

        return Jobs.TryGetValue(jobAbbreviation.Trim(), out var info) ? info : UnknownJob;
    }

    private static Vector4 Hex(uint rgb)
    {
        var r = ((rgb >> 16) & 0xFF) / 255f;
        var g = ((rgb >> 8) & 0xFF) / 255f;
        var b = (rgb & 0xFF) / 255f;
        return new Vector4(r, g, b, 1f);
    }
}

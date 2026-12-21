using System;
using System.Collections.Generic;

namespace AetherMeter.Data;

public sealed record CombatantData(
    string Name,
    string Job,
    double Dps,
    long Damage,
    double DamagePercent,
    double CritPercent,
    double DirectHitPercent,
    double CritDirectHitPercent,
    string MaxHit,
    int Deaths,
    bool IsSelf);

public sealed record EncounterData(
    string Title,
    string Duration,
    int DurationSeconds,
    double EncounterDps,
    long TotalDamage,
    bool IsActive,
    IReadOnlyList<CombatantData> Combatants,
    DateTimeOffset UpdatedAt);

public static class MockEncounterFactory
{
    public static EncounterData CreateSample()
    {
        var combatants = new List<CombatantData>
        {
            new("YOU",            "PCT", 31482.6, 11333736, 17.8, 28.4, 34.1, 10.2, "Star Prism-194210",      0, true),
            new("Krile Baldesion","VPR", 30815.2, 11093472, 17.4, 26.1, 31.8,  9.4, "Ouroboros-148920",       0, false),
            new("Estinien Wyrm",  "DRG", 29440.8, 10598688, 16.6, 29.7, 29.0,  9.8, "Stardiver-131440",       0, false),
            new("Y'shtola Rhul",  "DNC", 24110.4,  8679744, 13.6, 25.0, 30.2,  8.1, "Technical Finish-112050",0, false),
            new("Thancred Waters","GNB", 19842.1,  7143156, 11.2, 24.3, 27.5,  7.3, "Double Down-98430",      0, false),
            new("G'raha Tia",     "PLD", 18910.5,  6807780, 10.7, 23.1, 24.9,  6.5, "Blade of Honor-92110",   0, false),
            new("Alphinaud Lev.", "SGE", 11820.3,  4255308,  6.7, 22.8, 14.0,  3.8, "Phlegma III-58320",      0, false),
            new("Urianger Aug.",  "AST", 10495.9,  3778524,  6.0, 21.4, 12.2,  3.1, "Earthly Star-46910",     0, false),
        };

        return new EncounterData(
            Title: "Mock Raid Encounter (Test Mode)",
            Duration: "06:00",
            DurationSeconds: 360,
            EncounterDps: 176917.8,
            TotalDamage: 63690408,
            IsActive: true,
            Combatants: combatants,
            UpdatedAt: DateTimeOffset.UtcNow);
    }
}

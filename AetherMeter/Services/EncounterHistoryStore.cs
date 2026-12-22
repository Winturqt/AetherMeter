using System;
using System.Collections.Generic;
using AetherMeter.Data;

namespace AetherMeter.Services;

public sealed record HistoricalEncounter(
    int PullNumber,
    DateTimeOffset RecordedAt,
    EncounterData Encounter,
    IReadOnlyDictionary<string, IReadOnlyList<DeathRecord>> DeathsByPlayer);

public sealed class EncounterHistoryStore
{
    private const int MaxEntries = 15;
    private readonly object sync = new();
    private readonly List<HistoricalEncounter> history = new();
    private int nextPullNumber = 1;

    public IReadOnlyList<HistoricalEncounter> GetAll()
    {
        lock (this.sync)
        {
            return this.history.ToArray();
        }
    }

    public int Count
    {
        get
        {
            lock (this.sync)
            {
                return this.history.Count;
            }
        }
    }

    public void Archive(EncounterData? encounter, IReadOnlyDictionary<string, IReadOnlyList<DeathRecord>>? deathsByPlayer = null)
    {
        if (encounter == null || encounter.TotalDamage <= 0 || encounter.Combatants.Count == 0)
        {
            return;
        }

        lock (this.sync)
        {
            // Avoid archiving exact duplicate snapshots back-to-back.
            if (this.history.Count > 0)
            {
                var latest = this.history[0].Encounter;
                if (latest.TotalDamage == encounter.TotalDamage &&
                    latest.DurationSeconds == encounter.DurationSeconds &&
                    string.Equals(latest.Title, encounter.Title, StringComparison.Ordinal))
                {
                    return;
                }
            }

            var frozen = encounter with { IsActive = false };
            var deaths = deathsByPlayer ?? new Dictionary<string, IReadOnlyList<DeathRecord>>(StringComparer.OrdinalIgnoreCase);

            this.history.Insert(0, new HistoricalEncounter(
                PullNumber: this.nextPullNumber++,
                RecordedAt: DateTimeOffset.Now,
                Encounter: frozen,
                DeathsByPlayer: deaths));

            if (this.history.Count > MaxEntries)
            {
                this.history.RemoveAt(this.history.Count - 1);
            }
        }
    }

    public void Clear()
    {
        lock (this.sync)
        {
            this.history.Clear();
            this.nextPullNumber = 1;
        }
    }
}

using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;

namespace AetherMeter.Services;

public sealed record IncomingCombatEvent(
    DateTimeOffset Timestamp,
    string SourceName,
    string ActionName,
    long Amount,
    bool IsHeal,
    bool IsCrit,
    bool IsDirectHit,
    uint TargetHpAfter,
    uint TargetMaxHp);

public sealed record DeathRecord(
    int DeathNumber,
    DateTimeOffset DiedAt,
    string PlayerName,
    string Job,
    IReadOnlyList<IncomingCombatEvent> Events);

public sealed class DeathRecapTracker : IDisposable
{
    private const double BufferWindowSeconds = 12.0;
    private const double RecapWindowSeconds = 10.0;

    private readonly IFramework framework;
    private readonly IObjectTable objectTable;
    private readonly IPartyList partyList;
    private readonly object sync = new();

    private readonly Dictionary<uint, List<IncomingCombatEvent>> recentByEntity = new();
    private readonly Dictionary<uint, bool> wasAliveByEntity = new();
    private readonly Dictionary<string, List<DeathRecord>> deathsByPlayerName = new(StringComparer.OrdinalIgnoreCase);

    public DeathRecapTracker(IFramework framework, IObjectTable objectTable, IPartyList partyList)
    {
        this.framework = framework;
        this.objectTable = objectTable;
        this.partyList = partyList;

        this.framework.Update += OnFrameworkUpdate;
    }

    public void RecordIncomingEvent(
        uint targetEntityId,
        string sourceName,
        string actionName,
        long amount,
        bool isHeal,
        bool isCrit,
        bool isDirectHit,
        uint targetHp,
        uint targetMaxHp)
    {
        if (amount <= 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var ev = new IncomingCombatEvent(
            Timestamp: now,
            SourceName: sourceName,
            ActionName: actionName,
            Amount: amount,
            IsHeal: isHeal,
            IsCrit: isCrit,
            IsDirectHit: isDirectHit,
            TargetHpAfter: targetHp,
            TargetMaxHp: targetMaxHp);

        lock (this.sync)
        {
            if (!this.recentByEntity.TryGetValue(targetEntityId, out var list))
            {
                list = new List<IncomingCombatEvent>(16);
                this.recentByEntity[targetEntityId] = list;
            }

            list.Add(ev);
            PruneOldEventsLocked(list, now);
        }
    }

    public IReadOnlyList<DeathRecord> GetDeathsForPlayer(string playerName, bool isSelf, bool isTestMode)
    {
        if (isTestMode)
        {
            return GetMockDeaths(playerName);
        }

        lock (this.sync)
        {
            if (isSelf)
            {
                var localName = this.objectTable.LocalPlayer?.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(localName) &&
                    this.deathsByPlayerName.TryGetValue(localName, out var localList))
                {
                    return localList.ToArray();
                }
            }

            return this.deathsByPlayerName.TryGetValue(playerName, out var list)
                ? list.ToArray()
                : Array.Empty<DeathRecord>();
        }
    }

    public int GetDeathCount(string playerName, bool isSelf)
    {
        lock (this.sync)
        {
            if (isSelf)
            {
                var localName = this.objectTable.LocalPlayer?.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(localName) &&
                    this.deathsByPlayerName.TryGetValue(localName, out var localList))
                {
                    return localList.Count;
                }
            }

            return this.deathsByPlayerName.TryGetValue(playerName, out var list) ? list.Count : 0;
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<DeathRecord>> SnapshotAllDeaths()
    {
        lock (this.sync)
        {
            var copy = new Dictionary<string, IReadOnlyList<DeathRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (playerName, list) in this.deathsByPlayerName)
            {
                if (list.Count > 0)
                {
                    copy[playerName] = list.ToArray();
                }
            }

            return copy;
        }
    }

    public void Clear()
    {
        lock (this.sync)
        {
            this.recentByEntity.Clear();
            this.deathsByPlayerName.Clear();
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var local = this.objectTable.LocalPlayer;
        if (local != null)
        {
            CheckPlayerAliveState(local);
        }

        foreach (var member in this.partyList)
        {
            if (member.GameObject is IPlayerCharacter pc && (local == null || pc.EntityId != local.EntityId))
            {
                CheckPlayerAliveState(pc);
            }
        }
    }

    private void CheckPlayerAliveState(IPlayerCharacter player)
    {
        var entityId = player.EntityId;
        var isAlive = player.CurrentHp > 0;

        lock (this.sync)
        {
            if (this.wasAliveByEntity.TryGetValue(entityId, out var wasAlive))
            {
                if (wasAlive && !isAlive)
                {
                    SnapshotDeathLocked(player);
                }
            }

            this.wasAliveByEntity[entityId] = isAlive;
        }
    }

    private void SnapshotDeathLocked(IPlayerCharacter player)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-RecapWindowSeconds);
        var events = new List<IncomingCombatEvent>();

        if (this.recentByEntity.TryGetValue(player.EntityId, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Timestamp >= cutoff)
                {
                    events.Add(list[i]);
                }
            }
        }

        var name = player.Name.TextValue;
        var job = player.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty;

        if (!this.deathsByPlayerName.TryGetValue(name, out var deaths))
        {
            deaths = new List<DeathRecord>();
            this.deathsByPlayerName[name] = deaths;
        }

        deaths.Add(new DeathRecord(
            DeathNumber: deaths.Count + 1,
            DiedAt: now,
            PlayerName: name,
            Job: job,
            Events: events));
    }

    private static void PruneOldEventsLocked(List<IncomingCombatEvent> list, DateTimeOffset now)
    {
        var cutoff = now.AddSeconds(-BufferWindowSeconds);
        while (list.Count > 0 && list[0].Timestamp < cutoff)
        {
            list.RemoveAt(0);
        }
    }

    private static IReadOnlyList<DeathRecord> GetMockDeaths(string playerName)
    {
        if (!string.Equals(playerName, "Estinien Wyrm", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<DeathRecord>();
        }

        var now = DateTimeOffset.Now;
        var d1 = now.AddMinutes(-3).AddSeconds(-14);
        var d2 = now.AddMinutes(-1).AddSeconds(-8);

        return
        [
            new DeathRecord(
                DeathNumber: 1,
                DiedAt: d1,
                PlayerName: "Estinien Wyrm",
                Job: "DRG",
                Events:
                [
                    new(d1.AddSeconds(-8.6), "Raid Boss", "Raidwide AoE", 46820, false, false, false, 63180, 110000),
                    new(d1.AddSeconds(-6.1), "Alphinaud Lev.", "Ixochole", 24500, true, false, false, 87680, 110000),
                    new(d1.AddSeconds(-3.2), "Raid Boss", "Spread Marker", 58410, false, false, false, 29270, 110000),
                    new(d1.AddSeconds(-0.3), "Raid Boss", "Floor AoE (Avoidable)", 61200, false, true, false, 0, 110000),
                ]),
            new DeathRecord(
                DeathNumber: 2,
                DiedAt: d2,
                PlayerName: "Estinien Wyrm",
                Job: "DRG",
                Events:
                [
                    new(d2.AddSeconds(-7.4), "Raid Boss", "Stack Marker", 52100, false, false, false, 57900, 110000),
                    new(d2.AddSeconds(-4.5), "Urianger Aug.", "Helios Conjunction", 19800, true, false, false, 77700, 110000),
                    new(d2.AddSeconds(-1.8), "Raid Boss", "Multi-Hit Raidwide", 44250, false, false, false, 33450, 110000),
                    new(d2.AddSeconds(-0.2), "Raid Boss", "Multi-Hit Raidwide", 45180, false, false, false, 0, 110000),
                ]),
        ];
    }

    public void Dispose()
    {
        this.framework.Update -= OnFrameworkUpdate;
    }
}

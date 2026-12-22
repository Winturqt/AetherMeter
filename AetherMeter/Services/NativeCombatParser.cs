using System;
using System.Collections.Generic;
using System.Numerics;
using AetherMeter.Data;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Network;
using Lumina.Excel;
using LuminaAction = Lumina.Excel.Sheets.Action;

namespace AetherMeter.Services;

public sealed unsafe class NativeCombatParser : IDisposable
{
    private const byte EffectTypeDamage = 3;
    private const byte EffectTypeHeal = 4;
    private const byte EffectTypeBlockedDamage = 5;
    private const byte EffectTypeParriedDamage = 6;
    private const byte FlagCrit = 0x20;
    private const byte FlagDirectHit = 0x40;
    private const byte FlagLargeDamage = 0x40;
    private const uint ActorControlCategoryDoT = 0x605;
    private const uint ActorControlCategoryLegacyDoT = 0x17;
    private const uint ActorControlDoTDamageType = 3;
    private const uint InvalidEntityId = 0xE0000000;

    private delegate void ReceiveActionEffectDelegate(
        uint casterEntityId,
        Character* casterPtr,
        Vector3* targetPos,
        ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId* targetEntityIds);

    private delegate void HandleActorControlPacketDelegate(
        uint entityId,
        uint category,
        uint arg1,
        uint arg2,
        uint arg3,
        uint arg4,
        uint arg5,
        uint arg6,
        uint arg7,
        uint arg8,
        GameObjectId targetId,
        bool isRecorded);

    private readonly IObjectTable objectTable;
    private readonly IPartyList partyList;
    private readonly DeathRecapTracker deathRecapTracker;
    private readonly IPluginLog log;
    private readonly ExcelSheet<LuminaAction>? actionSheet;
    private readonly Hook<ReceiveActionEffectDelegate>? receiveHook;
    private readonly Hook<HandleActorControlPacketDelegate>? actorControlHook;
    private readonly object sync = new();

    private readonly Dictionary<uint, MutableCombatant> combatants = new();
    private readonly Dictionary<string, (DateTimeOffset LastActionAt, DateTimeOffset LastCdhAt)> playerAnimTimings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> damageByTargetName = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? encounterStart;
    private DateTimeOffset? lastDamageTime;
    private string encounterTitle = "Encounter";

    public string? PrimaryTargetName
    {
        get
        {
            lock (this.sync)
            {
                return !string.IsNullOrWhiteSpace(this.encounterTitle) &&
                       !string.Equals(this.encounterTitle, "Encounter", StringComparison.OrdinalIgnoreCase)
                    ? this.encounterTitle
                    : null;
            }
        }
    }

    public bool IsHookActive => this.receiveHook is { IsEnabled: true };
    public string? HookError { get; private set; }
    public bool PartyAndSelfOnly { get; set; } = true;
    public bool OwnDoTsOnly { get; set; } = true;
    public int InactivityResetSeconds { get; set; } = 30;
    public DateTimeOffset LastLocalPlayerDamageAt { get; private set; } = DateTimeOffset.MinValue;
    public DateTimeOffset LastLocalPlayerActionAt { get; private set; } = DateTimeOffset.MinValue;
    public DateTimeOffset LastLocalPlayerCdhAt { get; private set; } = DateTimeOffset.MinValue;

    public NativeCombatParser(
        IGameInteropProvider gameInteropProvider,
        IObjectTable objectTable,
        IPartyList partyList,
        IDataManager dataManager,
        DeathRecapTracker deathRecapTracker,
        IPluginLog log)
    {
        this.objectTable = objectTable;
        this.partyList = partyList;
        this.deathRecapTracker = deathRecapTracker;
        this.log = log;
        this.actionSheet = dataManager.GetExcelSheet<LuminaAction>();

        try
        {
            var address = ActionEffectHandler.Addresses.Receive.Value;
            this.receiveHook = gameInteropProvider.HookFromAddress<ReceiveActionEffectDelegate>(
                (nint)address,
                OnReceiveActionEffect);
            this.receiveHook.Enable();
            this.log.Information($"NativeCombatParser hooked ActionEffectHandler.Receive at 0x{address:X}");

            var actorControlAddress = PacketDispatcher.Addresses.HandleActorControlPacket.Value;
            this.actorControlHook = gameInteropProvider.HookFromAddress<HandleActorControlPacketDelegate>(
                (nint)actorControlAddress,
                OnHandleActorControlPacket);
            this.actorControlHook.Enable();
            this.log.Information($"NativeCombatParser hooked PacketDispatcher.HandleActorControlPacket at 0x{actorControlAddress:X}");
        }
        catch (Exception ex)
        {
            this.HookError = ex.Message;
            this.log.Error(ex, "Failed to initialize NativeCombatParser hooks");
        }
    }

    public void ResetEncounter()
    {
        lock (this.sync)
        {
            this.combatants.Clear();
            this.playerAnimTimings.Clear();
            this.damageByTargetName.Clear();
            this.encounterStart = null;
            this.lastDamageTime = null;
            this.encounterTitle = "Encounter";
        }

        this.deathRecapTracker.Clear();
    }

    public (DateTimeOffset LastActionAt, DateTimeOffset LastCdhAt) GetPlayerAnimTimings(string playerName, bool isSelf)
    {
        if (isSelf)
        {
            return (this.LastLocalPlayerActionAt, this.LastLocalPlayerCdhAt);
        }

        lock (this.sync)
        {
            return this.playerAnimTimings.TryGetValue(playerName, out var timings)
                ? timings
                : (DateTimeOffset.MinValue, DateTimeOffset.MinValue);
        }
    }

    /// <summary>
    /// Returns dimensionless (RdpsRatio, AdpsRatio) = (RdpsDamage / Damage, AdpsDamage / Damage)
    /// so IINACT WebSocket mode can apply live raid-buff attribution without any encounter-timer mismatch.
    /// </summary>
    public (double RdpsRatio, double AdpsRatio, bool HasData) GetLiveBuffRatios(string playerName, bool isSelf)
    {
        lock (this.sync)
        {
            foreach (var c in this.combatants.Values)
            {
                if ((isSelf && c.IsSelf) || (!isSelf && string.Equals(c.Name, playerName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (c.Damage <= 0)
                    {
                        return (1d, 1d, false);
                    }

                    return (
                        Math.Max(0d, c.RdpsDamage) / c.Damage,
                        Math.Max(0d, c.AdpsDamage) / c.Damage,
                        true);
                }
            }

            return (1d, 1d, false);
        }
    }

    public EncounterData? GetSnapshot()
    {
        lock (this.sync)
        {
            if (this.encounterStart == null || this.combatants.Count == 0)
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var lastHit = this.lastDamageTime ?? now;
            var isActive = (now - lastHit).TotalSeconds <= Math.Max(5, this.InactivityResetSeconds);

            var endRef = isActive ? now : lastHit;
            var elapsedSeconds = Math.Max(1d, (endRef - this.encounterStart.Value).TotalSeconds);
            var durationSpan = TimeSpan.FromSeconds(elapsedSeconds);
            var durationText = $"{(int)durationSpan.TotalMinutes:00}:{durationSpan.Seconds:00}";

            long totalDamage = 0;
            foreach (var c in this.combatants.Values)
            {
                totalDamage += c.Damage;
            }

            var list = new List<CombatantData>(this.combatants.Count);
            foreach (var c in this.combatants.Values)
            {
                var dps = c.Damage / elapsedSeconds;
                var rdps = Math.Max(0d, c.RdpsDamage) / elapsedSeconds;
                var adps = Math.Max(0d, c.AdpsDamage) / elapsedSeconds;
                var dmgPct = totalDamage > 0 ? (c.Damage * 100d) / totalDamage : 0d;
                var critPct = c.Hits > 0 ? (c.Crits * 100d) / c.Hits : 0d;
                var dhPct = c.Hits > 0 ? (c.DirectHits * 100d) / c.Hits : 0d;
                var cdhPct = c.Hits > 0 ? (c.CritDirectHits * 100d) / c.Hits : 0d;
                var maxHitText = c.MaxHitDamage > 0
                    ? $"{c.MaxHitAction}-{c.MaxHitDamage:N0}"
                    : string.Empty;

                list.Add(new CombatantData(
                    Name: c.IsSelf ? "YOU" : c.Name,
                    Job: c.Job,
                    Dps: dps,
                    Rdps: rdps,
                    Adps: adps,
                    Damage: c.Damage,
                    DamagePercent: dmgPct,
                    CritPercent: critPct,
                    DirectHitPercent: dhPct,
                    CritDirectHitPercent: cdhPct,
                    MaxHit: maxHitText,
                    Deaths: this.deathRecapTracker.GetDeathCount(c.Name, c.IsSelf),
                    IsSelf: c.IsSelf));
            }

            list.Sort((a, b) => b.Dps.CompareTo(a.Dps));

            return new EncounterData(
                Title: this.encounterTitle,
                Duration: durationText,
                DurationSeconds: (int)elapsedSeconds,
                EncounterDps: totalDamage / elapsedSeconds,
                TotalDamage: totalDamage,
                IsActive: isActive,
                Combatants: list,
                UpdatedAt: now);
        }
    }

    private void OnReceiveActionEffect(
        uint casterEntityId,
        Character* casterPtr,
        Vector3* targetPos,
        ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId* targetEntityIds)
    {
        try
        {
            if (header != null && effects != null && targetEntityIds != null && header->NumTargets > 0)
            {
                ProcessActionEffect(casterEntityId, header, effects, targetEntityIds);
            }
        }
        catch (Exception ex)
        {
            this.log.Debug($"NativeCombatParser error: {ex.Message}");
        }

        this.receiveHook!.Original(casterEntityId, casterPtr, targetPos, header, effects, targetEntityIds);
    }

    private void OnHandleActorControlPacket(
        uint entityId,
        uint category,
        uint arg1,
        uint arg2,
        uint arg3,
        uint arg4,
        uint arg5,
        uint arg6,
        uint arg7,
        uint arg8,
        GameObjectId targetId,
        bool isRecorded)
    {
        try
        {
            if (category == ActorControlCategoryDoT && arg2 > 0)
            {
                // Category 0x605: arg1 = statusId (0 if combined), arg2 = damage amount, arg3 = sourceEntityId.
                ProcessDoTTick(entityId, arg1, arg2, arg3);
            }
            else if (category == ActorControlCategoryLegacyDoT && arg2 == ActorControlDoTDamageType && arg3 > 0)
            {
                ProcessDoTTick(entityId, arg1, arg3, arg4);
            }
        }
        catch (Exception ex)
        {
            this.log.Debug($"NativeCombatParser DoT hook error: {ex.Message}");
        }

        this.actorControlHook!.Original(entityId, category, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, targetId, isRecorded);
    }

    private void ProcessDoTTick(uint targetEntityId, uint statusId, uint damageAmount, uint sourceEntityId)
    {
        var targetObj = this.objectTable.SearchByEntityId(targetEntityId);
        // Only count DoT ticks dealt to non-player targets (enemies / striking dummies).
        if (targetObj is not IBattleChara targetChara || targetObj is IPlayerCharacter)
        {
            return;
        }

        var targetName = !string.IsNullOrWhiteSpace(targetChara.Name.TextValue)
            ? targetChara.Name.TextValue
            : null;

        // 1. Direct source attribution (e.g., local player DoT ticks and ground AoEs).
        if (sourceEntityId != 0 && sourceEntityId != InvalidEntityId)
        {
            var player = ResolveTrackedPlayer(sourceEntityId);
            if (player != null)
            {
                if (this.OwnDoTsOnly)
                {
                    var self = this.objectTable.LocalPlayer;
                    if (self == null || player.EntityId != self.EntityId)
                    {
                        return;
                    }
                }

                RecordDamage(player, damageAmount, 1, 0, 0, 0, damageAmount, "DoT", targetName, targetChara);
                return;
            }
        }

        if (this.OwnDoTsOnly)
        {
            return;
        }

        // 2. Combined DoT tick: check active detrimental statuses on the target.
        var weights = new Dictionary<uint, (IPlayerCharacter Player, int Count)>();
        var totalWeight = 0;

        foreach (var status in targetChara.StatusList)
        {
            if (status.StatusId == 0 || status.SourceId == 0 || status.SourceId == InvalidEntityId)
            {
                continue;
            }

            if (statusId != 0 && status.StatusId != statusId)
            {
                continue;
            }

            var player = ResolveTrackedPlayer(status.SourceId);
            if (player == null)
            {
                continue;
            }

            if (weights.TryGetValue(player.EntityId, out var existing))
            {
                weights[player.EntityId] = (existing.Player, existing.Count + 1);
            }
            else
            {
                weights[player.EntityId] = (player, 1);
            }

            totalWeight++;
        }

        if (totalWeight > 0)
        {
            foreach (var (_, (player, count)) in weights)
            {
                var share = (long)Math.Round(damageAmount * (count / (double)totalWeight));
                if (share > 0)
                {
                    RecordDamage(player, share, 1, 0, 0, 0, 0, string.Empty, targetName, targetChara);
                }
            }

            return;
        }

        // 3. Fallback when solo (e.g., DoT ticked on the exact frame it expired): credit local player if targeting it or sole active combatant.
        var localPlayer = this.objectTable.LocalPlayer;
        if (localPlayer != null)
        {
            var isTargeting = localPlayer.TargetObjectId == targetChara.GameObjectId;
            lock (this.sync)
            {
                if (isTargeting || (this.combatants.Count == 1 && this.combatants.ContainsKey(localPlayer.EntityId)))
                {
                    RecordDamageLocked(localPlayer, damageAmount, 1, 0, 0, 0, 0, string.Empty, targetName);
                }
            }
        }
    }

    private IPlayerCharacter? ResolveTrackedPlayer(uint entityId)
    {
        var obj = this.objectTable.SearchByEntityId(entityId);
        if (obj == null)
        {
            return null;
        }

        if (obj is IBattleNpc npc && npc.OwnerId != 0 && npc.OwnerId != InvalidEntityId)
        {
            obj = this.objectTable.SearchByEntityId(npc.OwnerId);
        }

        if (obj is not IPlayerCharacter player)
        {
            return null;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        var isSelf = localPlayer != null && player.EntityId == localPlayer.EntityId;
        if (this.PartyAndSelfOnly && !isSelf && !IsInParty(player.EntityId))
        {
            return null;
        }

        return player;
    }

    private void ProcessActionEffect(
        uint casterEntityId,
        ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId* targetEntityIds)
    {
        var casterObj = this.objectTable.SearchByEntityId(casterEntityId);
        var rawCasterName = casterObj != null && !string.IsNullOrWhiteSpace(casterObj.Name.TextValue)
            ? casterObj.Name.TextValue
            : "Unknown";
        var actionNameForRecap = ResolveActionName(header->ActionId);

        // Record incoming damage and healing on self & party members for Death Recap.
        RecordIncomingForDeathRecap(rawCasterName, actionNameForRecap, header, effects, targetEntityIds);

        if (casterObj == null)
        {
            return;
        }

        // Attribute pet / summon / turret damage back to its owner player.
        if (casterObj is IBattleNpc npc && npc.OwnerId != 0 && npc.OwnerId != InvalidEntityId)
        {
            casterObj = this.objectTable.SearchByEntityId(npc.OwnerId);
        }

        if (casterObj is not IPlayerCharacter player)
        {
            return;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        var isSelf = localPlayer != null && player.EntityId == localPlayer.EntityId;

        if (this.PartyAndSelfOnly && !isSelf && !IsInParty(player.EntityId))
        {
            return;
        }

        var numTargets = header->NumTargets;
        var actionId = header->ActionId;
        var actionName = ResolveActionName(actionId);

        long hitTotalDamage = 0;
        int hitCount = 0;
        int critCount = 0;
        int dhCount = 0;
        int cdhCount = 0;
        long maxSingleHit = 0;
        string? firstTargetName = null;
        IBattleChara? firstTargetChara = null;

        for (var t = 0; t < numTargets; t++)
        {
            var targetId = targetEntityIds[t].ObjectId;
            // Ignore self-damage / friendly hits.
            if (targetId == player.EntityId)
            {
                continue;
            }

            var targetEffects = effects[t].Effects;
            for (var e = 0; e < 8; e++)
            {
                var eff = targetEffects[e];
                if (eff.Type is not (EffectTypeDamage or EffectTypeBlockedDamage or EffectTypeParriedDamage))
                {
                    continue;
                }

                long damage = eff.Value;
                if ((eff.Param4 & FlagLargeDamage) != 0)
                {
                    damage += (long)eff.Param3 << 16;
                }

                if (damage <= 0)
                {
                    continue;
                }

                var isCrit = (eff.Param0 & FlagCrit) != 0;
                var isDh = (eff.Param0 & FlagDirectHit) != 0;

                hitTotalDamage += damage;
                hitCount++;
                if (isCrit) critCount++;
                if (isDh) dhCount++;
                if (isCrit && isDh) cdhCount++;
                if (damage > maxSingleHit) maxSingleHit = damage;

                if (firstTargetName == null)
                {
                    var targetObj = this.objectTable.SearchByEntityId(targetId);
                    if (targetObj != null && !string.IsNullOrWhiteSpace(targetObj.Name.TextValue))
                    {
                        firstTargetName = targetObj.Name.TextValue;
                        firstTargetChara = targetObj as IBattleChara;
                    }
                }
            }
        }

        if (hitTotalDamage <= 0)
        {
            return;
        }

        var nowAction = DateTimeOffset.UtcNow;
        if (isSelf)
        {
            this.LastLocalPlayerActionAt = nowAction;
        }

        lock (this.sync)
        {
            var prev = this.playerAnimTimings.TryGetValue(player.Name.TextValue, out var existing)
                ? existing
                : (DateTimeOffset.MinValue, DateTimeOffset.MinValue);
            this.playerAnimTimings[player.Name.TextValue] = (
                nowAction,
                cdhCount > 0 ? nowAction : prev.Item2);
        }

        RecordDamage(player, hitTotalDamage, hitCount, critCount, dhCount, cdhCount, maxSingleHit, actionName, firstTargetName, firstTargetChara);
    }

    private void RecordIncomingForDeathRecap(
        string sourceName,
        string actionName,
        ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects,
        GameObjectId* targetEntityIds)
    {
        var numTargets = header->NumTargets;
        var localPlayer = this.objectTable.LocalPlayer;

        for (var t = 0; t < numTargets; t++)
        {
            var targetId = targetEntityIds[t].ObjectId;
            var targetObj = this.objectTable.SearchByEntityId(targetId);
            if (targetObj is not IPlayerCharacter targetPlayer)
            {
                continue;
            }

            var isSelfTarget = localPlayer != null && targetPlayer.EntityId == localPlayer.EntityId;
            if (!isSelfTarget && !IsInParty(targetPlayer.EntityId))
            {
                continue;
            }

            var targetEffects = effects[t].Effects;
            for (var e = 0; e < 8; e++)
            {
                var eff = targetEffects[e];
                var isDamage = eff.Type is EffectTypeDamage or EffectTypeBlockedDamage or EffectTypeParriedDamage;
                var isHeal = eff.Type == EffectTypeHeal;
                if (!isDamage && !isHeal)
                {
                    continue;
                }

                long amount = eff.Value;
                if ((eff.Param4 & FlagLargeDamage) != 0)
                {
                    amount += (long)eff.Param3 << 16;
                }

                if (amount <= 0)
                {
                    continue;
                }

                var isCrit = (eff.Param0 & FlagCrit) != 0;
                var isDh = (eff.Param0 & FlagDirectHit) != 0;

                this.deathRecapTracker.RecordIncomingEvent(
                    targetEntityId: targetPlayer.EntityId,
                    sourceName: sourceName,
                    actionName: actionName,
                    amount: amount,
                    isHeal: isHeal,
                    isCrit: isCrit,
                    isDirectHit: isDh,
                    targetHp: targetPlayer.CurrentHp,
                    targetMaxHp: targetPlayer.MaxHp);
            }
        }
    }

    private void RecordDamage(
        IPlayerCharacter player,
        long damage,
        int hitCount,
        int critCount,
        int dhCount,
        int cdhCount,
        long maxSingleHit,
        string actionName,
        string? targetName,
        IBattleChara? targetChara = null)
    {
        // Collect external raid buffs on the attacker and debuffs on the target before acquiring the lock.
        // Uses multiplicative stacking (M = product of m_i) with normalized marginal shares so total rDPS == total DPS.
        var attackerJob = player.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty;
        var attackerRole = JobMeta.Get(attackerJob).Role;

        // Read this player's current self-calibrated unbuffed Crit/DH rates (Bayesian blend from 25% baseline).
        double estCritRate = RaidBuffInfo.DefaultCritRate;
        double estCritExtraDmg = RaidBuffInfo.DefaultCritExtraDamage;
        double estDhRate = RaidBuffInfo.DefaultDhRate;
        lock (this.sync)
        {
            if (this.combatants.TryGetValue(player.EntityId, out var existing))
            {
                estCritRate = existing.EstimatedCritRate;
                estCritExtraDmg = existing.EstimatedCritExtraDamage;
                estDhRate = existing.EstimatedDhRate;
            }
        }

        var isAutoCrit = !string.IsNullOrEmpty(actionName) && RaidBuffTable.AutoCritActions.Contains(actionName);
        var isAutoDh = !string.IsNullOrEmpty(actionName) && RaidBuffTable.AutoDhActions.Contains(actionName);

        foreach (var status in player.StatusList)
        {
            if (status.StatusId == 0)
            {
                continue;
            }

            if (RaidBuffTable.AutoCritStatuses.Contains(status.StatusId)) isAutoCrit = true;
            if (RaidBuffTable.AutoDhStatuses.Contains(status.StatusId)) isAutoDh = true;
        }

        List<(IPlayerCharacter Owner, double Mult, bool IsSingleTarget)>? activeBuffs = null;
        double combinedMultiplier = 1d;
        var hasCritBuff = isAutoCrit;
        var hasDhBuff = isAutoDh;

        foreach (var status in player.StatusList)
        {
            if (status.StatusId == 0 || status.SourceId == 0 || status.SourceId == InvalidEntityId)
            {
                continue;
            }

            if (!RaidBuffTable.PlayerBuffs.TryGetValue(status.StatusId, out var buffInfo))
            {
                continue;
            }

            if (buffInfo.CritRateBonus > 0d) hasCritBuff = true;
            if (buffInfo.DirectHitRateBonus > 0d) hasDhBuff = true;

            if (status.SourceId == player.EntityId)
            {
                continue;
            }

            var owner = ResolveTrackedPlayer(status.SourceId);
            if (owner == null || owner.EntityId == player.EntityId)
            {
                continue;
            }

            var mult = RaidBuffTable.ResolveMultiplier(
                status.StatusId,
                status.Param,
                buffInfo,
                attackerRole,
                estCritRate,
                estCritExtraDmg,
                estDhRate,
                isAutoCrit,
                isAutoDh);
            if (mult <= 1d)
            {
                continue;
            }

            activeBuffs ??= new List<(IPlayerCharacter, double, bool)>(4);
            activeBuffs.Add((owner, mult, buffInfo.IsSingleTarget));
            combinedMultiplier *= mult;
        }

        if (targetChara != null)
        {
            foreach (var status in targetChara.StatusList)
            {
                if (status.StatusId == 0 || status.SourceId == 0 || status.SourceId == InvalidEntityId)
                {
                    continue;
                }

                if (!RaidBuffTable.EnemyDebuffs.TryGetValue(status.StatusId, out var debuffInfo))
                {
                    continue;
                }

                if (debuffInfo.CritRateBonus > 0d) hasCritBuff = true;
                if (debuffInfo.DirectHitRateBonus > 0d) hasDhBuff = true;

                if (status.SourceId == player.EntityId)
                {
                    continue;
                }

                var owner = ResolveTrackedPlayer(status.SourceId);
                if (owner == null || owner.EntityId == player.EntityId)
                {
                    continue;
                }

                var mult = RaidBuffTable.ResolveMultiplier(
                    status.StatusId,
                    status.Param,
                    debuffInfo,
                    attackerRole,
                    estCritRate,
                    estCritExtraDmg,
                    estDhRate,
                    isAutoCrit,
                    isAutoDh);
                if (mult <= 1d)
                {
                    continue;
                }

                activeBuffs ??= new List<(IPlayerCharacter, double, bool)>(4);
                activeBuffs.Add((owner, mult, debuffInfo.IsSingleTarget));
                combinedMultiplier *= mult;
            }
        }

        lock (this.sync)
        {
            RecordDamageLocked(
                player,
                damage,
                hitCount,
                critCount,
                dhCount,
                cdhCount,
                maxSingleHit,
                actionName,
                targetName,
                activeBuffs,
                combinedMultiplier,
                !hasCritBuff,
                !hasDhBuff);
        }
    }

    private void RecordDamageLocked(
        IPlayerCharacter player,
        long damage,
        int hitCount,
        int critCount,
        int dhCount,
        int cdhCount,
        long maxSingleHit,
        string actionName,
        string? targetName,
        List<(IPlayerCharacter Owner, double Mult, bool IsSingleTarget)>? activeBuffs = null,
        double combinedMultiplier = 1d,
        bool isUnbuffedCrit = false,
        bool isUnbuffedDh = false)
    {
        var localPlayer = this.objectTable.LocalPlayer;
        var isSelf = localPlayer != null && player.EntityId == localPlayer.EntityId;
        var now = DateTimeOffset.UtcNow;

        if (this.lastDamageTime != null &&
            (now - this.lastDamageTime.Value).TotalSeconds > Math.Max(5, this.InactivityResetSeconds))
        {
            this.combatants.Clear();
            this.damageByTargetName.Clear();
            this.encounterStart = null;
            this.encounterTitle = "Encounter";
        }

        this.encounterStart ??= now;
        this.lastDamageTime = now;

        if (isSelf)
        {
            this.LastLocalPlayerDamageAt = now;
            if (cdhCount > 0)
            {
                this.LastLocalPlayerCdhAt = now;
            }
        }

        if (!string.IsNullOrWhiteSpace(targetName))
        {
            this.damageByTargetName.TryGetValue(targetName, out var prevTargetDmg);
            var newTargetDmg = prevTargetDmg + damage;
            this.damageByTargetName[targetName] = newTargetDmg;

            // Always label the encounter by whichever enemy took the most total damage (boss > add).
            if (this.encounterTitle == "Encounter" ||
                !this.damageByTargetName.TryGetValue(this.encounterTitle, out var currentTitleDmg) ||
                newTargetDmg >= currentTitleDmg)
            {
                this.encounterTitle = targetName;
            }
        }

        var entry = GetOrCreateCombatantLocked(player, localPlayer);

        entry.Damage += damage;
        entry.Hits += hitCount;
        entry.Crits += critCount;
        entry.DirectHits += dhCount;
        entry.CritDirectHits += cdhCount;

        // Only calibrate from direct action hits (exclude DoTs which don't report per-tick crit/DH flags).
        if (!string.IsNullOrEmpty(actionName) && actionName != "DoT" && hitCount > 0)
        {
            if (isUnbuffedCrit)
            {
                entry.UnbuffedCritHits += hitCount;
                entry.UnbuffedCrits += critCount;
            }

            if (isUnbuffedDh)
            {
                entry.UnbuffedDhHits += hitCount;
                entry.UnbuffedDirectHits += dhCount;
            }
        }

        if (activeBuffs != null && activeBuffs.Count > 0 && combinedMultiplier > 1d)
        {
            // Base damage without any external raid buffs, and total multiplicative buff gain.
            var baseDamage = damage / combinedMultiplier;
            var totalBuffGain = damage - baseDamage;

            // Normalize each buff's marginal contribution (1 - 1/m_i) so shares sum exactly to totalBuffGain.
            double weightSum = 0d;
            for (var i = 0; i < activeBuffs.Count; i++)
            {
                weightSum += 1d - (1d / activeBuffs[i].Mult);
            }

            double adpsRemoved = 0d;
            if (weightSum > 0d)
            {
                for (var i = 0; i < activeBuffs.Count; i++)
                {
                    var (owner, mult, isSingleTarget) = activeBuffs[i];
                    var weight = 1d - (1d / mult);
                    var share = totalBuffGain * (weight / weightSum);

                    if (isSingleTarget)
                    {
                        adpsRemoved += share;
                    }

                    var ownerEntry = GetOrCreateCombatantLocked(owner, localPlayer);
                    ownerEntry.RdpsDamage += share;
                }
            }

            entry.RdpsDamage += baseDamage;
            entry.AdpsDamage += damage - adpsRemoved;
        }
        else
        {
            entry.RdpsDamage += damage;
            entry.AdpsDamage += damage;
        }

        if (maxSingleHit > entry.MaxHitDamage && !string.IsNullOrWhiteSpace(actionName))
        {
            entry.MaxHitDamage = maxSingleHit;
            entry.MaxHitAction = actionName;
        }
    }

    private MutableCombatant GetOrCreateCombatantLocked(IPlayerCharacter player, IPlayerCharacter? localPlayer)
    {
        var isSelf = localPlayer != null && player.EntityId == localPlayer.EntityId;
        var jobAbbrev = player.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty;
        var playerName = player.Name.TextValue;

        if (!this.combatants.TryGetValue(player.EntityId, out var entry))
        {
            entry = new MutableCombatant
            {
                Name = playerName,
                Job = jobAbbrev,
                IsSelf = isSelf,
            };
            this.combatants[player.EntityId] = entry;
        }
        else
        {
            entry.Name = playerName;
            if (!string.IsNullOrWhiteSpace(jobAbbrev))
            {
                entry.Job = jobAbbrev;
            }
        }

        return entry;
    }

    private bool IsInParty(uint entityId)
    {
        foreach (var member in this.partyList)
        {
            if (member.EntityId == entityId)
            {
                return true;
            }
        }

        return false;
    }

    private string ResolveActionName(uint actionId)
    {
        if (this.actionSheet != null && this.actionSheet.TryGetRow(actionId, out var row))
        {
            var name = row.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return $"Action #{actionId}";
    }

    public void Dispose()
    {
        this.receiveHook?.Dispose();
        this.actorControlHook?.Dispose();
    }

    private sealed class MutableCombatant
    {
        public string Name { get; set; } = string.Empty;
        public string Job { get; set; } = string.Empty;
        public bool IsSelf { get; set; }
        public long Damage { get; set; }
        public double RdpsDamage { get; set; }
        public double AdpsDamage { get; set; }
        public int Hits { get; set; }
        public int Crits { get; set; }
        public int DirectHits { get; set; }
        public int CritDirectHits { get; set; }
        public int UnbuffedCritHits { get; set; }
        public int UnbuffedCrits { get; set; }
        public int UnbuffedDhHits { get; set; }
        public int UnbuffedDirectHits { get; set; }
        public long MaxHitDamage { get; set; }
        public string MaxHitAction { get; set; } = string.Empty;

        // Bayesian blend from 25% baseline (prior weight = 20 hits) toward observed unbuffed rates.
        public double EstimatedCritRate =>
            Math.Clamp((this.UnbuffedCrits + 5.0d) / (this.UnbuffedCritHits + 20.0d), 0.05d, 0.50d);

        // FFXIV Critical Hit substat couples Crit rate and Crit bonus damage: +40% at 5% Crit, +60% at 25% Crit.
        public double EstimatedCritExtraDamage =>
            0.40d + Math.Max(0.0d, this.EstimatedCritRate - 0.05d);

        public double EstimatedDhRate =>
            Math.Clamp((this.UnbuffedDirectHits + 5.0d) / (this.UnbuffedDhHits + 20.0d), 0.00d, 0.55d);
    }
}

using System;
using System.Globalization;
using System.Numerics;
using AetherMeter.Data;
using AetherMeter.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

namespace AetherMeter.Windows;

public sealed class MeterWindow : Window
{
    private readonly Configuration config;
    private readonly NativeCombatParser nativeParser;
    private readonly OverlayWebSocketClient wsClient;
    private readonly JobSpriteManager jobSpriteManager;
    private readonly ICondition condition;
    private readonly ITextureProvider textureProvider;
    private readonly Action openConfigAction;
    private readonly EncounterData mockEncounter = MockEncounterFactory.CreateSample();
    private EncounterData? cachedEncounter;
    private DateTimeOffset lastRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset lastSeenLocalDamageAt = DateTimeOffset.MinValue;
    private DateTimeOffset lastSeenLocalCdhAt = DateTimeOffset.MinValue;
    private CombatDataSource lastDataSource;
    private double? lastSelfDps;
    private double? lastSelfCdhPct;
    private JobAnimState jobAnimState = JobAnimState.Idle;
    private DateTimeOffset jobAnimUpdatedAt = DateTimeOffset.MinValue;
    private DateTimeOffset cdhBurstUntil = DateTimeOffset.MinValue;
    private float smoothedSelfRatio = 1f;

    public MeterWindow(
        Configuration config,
        NativeCombatParser nativeParser,
        OverlayWebSocketClient wsClient,
        JobSpriteManager jobSpriteManager,
        ICondition condition,
        ITextureProvider textureProvider,
        Action openConfigAction)
        : base("AetherMeter###AetherMeterMain")
    {
        this.config = config;
        this.nativeParser = nativeParser;
        this.wsClient = wsClient;
        this.jobSpriteManager = jobSpriteManager;
        this.condition = condition;
        this.textureProvider = textureProvider;
        this.openConfigAction = openConfigAction;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(240, 80),
            MaximumSize = new Vector2(700, 900),
        };

        this.Size = new Vector2(330, 260);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.RespectCloseHotkey = false;
    }

    public override bool DrawConditions()
    {
        if (!this.config.ShowMeter)
        {
            return false;
        }

        if (this.config.HideInCutscenes &&
            (this.condition[ConditionFlag.OccupiedInCutSceneEvent] ||
             this.condition[ConditionFlag.WatchingCutscene] ||
             this.condition[ConditionFlag.WatchingCutscene78]))
        {
            return false;
        }

        if (this.config.HideOutOfCombat && !this.config.TestMode && !this.condition[ConditionFlag.InCombat])
        {
            return false;
        }

        return true;
    }

    public override void PreDraw()
    {
        var flags = ImGuiWindowFlags.NoTitleBar
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoFocusOnAppearing;

        if (this.config.LockWindow)
        {
            flags |= ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoResize;
        }

        this.Flags = flags;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 7f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.07f, 0.08f, 0.11f, this.config.WindowOpacity));
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(1);
        ImGui.PopStyleVar(3);
    }

    public void InvalidateCache()
    {
        this.cachedEncounter = null;
        this.lastRefresh = DateTimeOffset.MinValue;
        this.lastSelfDps = null;
        this.lastSelfCdhPct = null;
        this.jobAnimState = JobAnimState.Idle;
        this.cdhBurstUntil = DateTimeOffset.MinValue;
    }

    public override void Draw()
    {
        var latestLocalDamage = this.nativeParser.LastLocalPlayerDamageAt;
        var latestLocalCdh = this.nativeParser.LastLocalPlayerCdhAt;
        if (latestLocalCdh > this.lastSeenLocalCdhAt)
        {
            this.lastSeenLocalCdhAt = latestLocalCdh;
            if (!this.config.TestMode)
            {
                this.cdhBurstUntil = DateTimeOffset.UtcNow.AddSeconds(1.3);
            }
        }

        if (this.config.TestMode)
        {
            if (latestLocalDamage > this.lastSeenLocalDamageAt)
            {
                this.lastSeenLocalDamageAt = latestLocalDamage;
                this.config.TestMode = false;
                this.config.Save();
                InvalidateCache();
            }
        }
        else
        {
            this.lastSeenLocalDamageAt = latestLocalDamage;
        }

        var encounter = GetDisplayEncounter();

        if (ImGui.BeginPopupContextWindow("AetherMeterContextMenu"))
        {
            if (ImGui.MenuItem("Settings (/am config)"))
            {
                this.openConfigAction();
            }

            if (ImGui.MenuItem("Personal Mode (Self Only)", string.Empty, this.config.ShowSelfOnly))
            {
                this.config.ShowSelfOnly = !this.config.ShowSelfOnly;
                this.config.Save();
            }

            if (this.config.DataSource == CombatDataSource.NativeStandalone && ImGui.MenuItem("Reset Encounter (/am reset)"))
            {
                this.nativeParser.ResetEncounter();
                InvalidateCache();
            }

            if (ImGui.MenuItem("Lock Window Position & Size", string.Empty, this.config.LockWindow))
            {
                this.config.LockWindow = !this.config.LockWindow;
                this.config.Save();
            }

            ImGui.EndPopup();
        }

        if (this.config.ShowHeader)
        {
            DrawHeader(encounter);
            ImGui.Spacing();
        }

        if (encounter == null || encounter.Combatants.Count == 0)
        {
            DrawEmptyState();
            return;
        }

        if (this.config.ShowSelfOnly)
        {
            var selfIndex = -1;
            for (var i = 0; i < encounter.Combatants.Count; i++)
            {
                if (encounter.Combatants[i].IsSelf)
                {
                    selfIndex = i;
                    break;
                }
            }

            if (selfIndex < 0)
            {
                ImGui.TextColored(new Vector4(0.68f, 0.72f, 0.80f, 0.85f), "Waiting for your damage...");
                return;
            }

            var self = encounter.Combatants[selfIndex];
            DrawCombatantBar(selfIndex + 1, self, Math.Max(self.Dps, 1d));
            return;
        }

        var maxRows = Math.Clamp(this.config.MaxCombatants, 1, 24);
        var count = Math.Min(maxRows, encounter.Combatants.Count);
        var topDps = Math.Max(encounter.Combatants[0].Dps, 1d);

        for (var i = 0; i < count; i++)
        {
            DrawCombatantBar(i + 1, encounter.Combatants[i], topDps);
        }
    }

    private void DrawHeader(EncounterData? encounter)
    {
        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var availWidth = ImGui.GetContentRegionAvail().X;
        var lineHeight = ImGui.GetTextLineHeight();

        // Status indicator dot
        var dotColor = this.config.TestMode
            ? new Vector4(0.95f, 0.72f, 0.22f, 1f)
            : this.config.DataSource == CombatDataSource.NativeStandalone
                ? (this.nativeParser.IsHookActive
                    ? new Vector4(0.25f, 0.85f, 0.48f, 1f)
                    : new Vector4(0.90f, 0.30f, 0.32f, 1f))
                : this.wsClient.State switch
                {
                    ConnectionState.Connected => new Vector4(0.25f, 0.85f, 0.48f, 1f),
                    ConnectionState.Connecting => new Vector4(0.35f, 0.70f, 0.98f, 1f),
                    _ => new Vector4(0.90f, 0.30f, 0.32f, 1f),
                };

        var dotCenter = new Vector2(cursor.X + 4.5f, cursor.Y + (lineHeight * 0.5f));
        drawList.AddCircleFilled(dotCenter, 4f, ImGui.ColorConvertFloat4ToU32(dotColor));

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 14f);

        var title = encounter?.Title ?? "AetherMeter";
        var duration = encounter?.Duration ?? "00:00";
        var totalDpsText = encounter != null && encounter.EncounterDps > 0
            ? FormatDps(encounter.EncounterDps, this.config.RoundDpsToThousands)
            : (this.config.RoundDpsToThousands ? "0k" : "0");

        var rightText = $"{duration}  |  {totalDpsText}";
        var rightTextWidth = ImGui.CalcTextSize(rightText).X;
        var framePadX = ImGui.GetStyle().FramePadding.X * 2f;
        var cfgBtnWidth = Math.Max(18f, ImGui.CalcTextSize("*").X + framePadX);
        var resetBtnWidth = Math.Max(18f, ImGui.CalcTextSize("R").X + framePadX);
        var showReset = !this.config.TestMode && this.config.DataSource == CombatDataSource.NativeStandalone;
        var buttonGap = 4f;
        var buttonReserve = showReset
            ? resetBtnWidth + cfgBtnWidth + (buttonGap * 2f) + 4f
            : cfgBtnWidth + buttonGap + 4f;
        var contentRight = ImGui.GetWindowContentRegionMax().X;
        var maxTitleWidth = Math.Max(24f, availWidth - rightTextWidth - buttonReserve - 20f);

        var clippedTitle = TruncateText(title, maxTitleWidth);
        ImGui.TextColored(new Vector4(0.92f, 0.94f, 0.98f, 0.95f), clippedTitle);

        var rightStartX = contentRight - rightTextWidth - buttonReserve;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX() + 6f, rightStartX));
        ImGui.TextColored(new Vector4(0.70f, 0.75f, 0.85f, 0.90f), rightText);

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(1f, 1f, 1f, 0.06f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.16f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.24f));

        var cfgX = contentRight - cfgBtnWidth;
        if (showReset)
        {
            var resetX = cfgX - buttonGap - resetBtnWidth;
            ImGui.SameLine(resetX);
            if (ImGui.SmallButton("R##AetherMeterReset"))
            {
                this.nativeParser.ResetEncounter();
                InvalidateCache();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Reset Encounter (/am reset)");
            }
        }

        ImGui.SameLine(cfgX);
        if (ImGui.SmallButton("*##AetherMeterCfg"))
        {
            this.openConfigAction();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Open AetherMeter Settings (/am config)");
        }

        ImGui.PopStyleColor(3);

        // Subtle separator line
        var sepY = ImGui.GetCursorScreenPos().Y + 1f;
        drawList.AddLine(
            new Vector2(cursor.X, sepY),
            new Vector2(cursor.X + availWidth, sepY),
            ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.10f)));
    }

    private EncounterData? GetDisplayEncounter()
    {
        if (this.config.TestMode)
        {
            return this.mockEncounter;
        }

        if (this.lastDataSource != this.config.DataSource)
        {
            this.lastDataSource = this.config.DataSource;
            InvalidateCache();
        }

        var now = DateTimeOffset.UtcNow;
        var interval = Math.Clamp(this.config.RefreshIntervalSeconds, 0.1f, 10.0f);
        var effectiveInterval = this.cachedEncounter == null ? Math.Min(interval, 0.25f) : interval;

        if ((now - this.lastRefresh).TotalSeconds >= effectiveInterval)
        {
            this.cachedEncounter = this.config.DataSource == CombatDataSource.NativeStandalone
                ? this.nativeParser.GetSnapshot()
                : this.wsClient.CurrentEncounter;
            this.lastRefresh = now;
            UpdateJobAnimStateFromEncounter(this.cachedEncounter, now);
        }

        return this.cachedEncounter;
    }

    private void UpdateJobAnimStateFromEncounter(EncounterData? encounter, DateTimeOffset now)
    {
        if (encounter == null)
        {
            this.lastSelfDps = null;
            this.lastSelfCdhPct = null;
            this.jobAnimState = JobAnimState.Idle;
            return;
        }

        CombatantData? self = null;
        for (var i = 0; i < encounter.Combatants.Count; i++)
        {
            if (encounter.Combatants[i].IsSelf)
            {
                self = encounter.Combatants[i];
                break;
            }
        }

        if (self == null)
        {
            return;
        }

        // In WebSocket mode, also trigger CDH burst if CritDirectHit% ticks upward.
        if (this.config.DataSource == CombatDataSource.OverlayWebSocket &&
            this.lastSelfCdhPct != null &&
            self.CritDirectHitPercent > this.lastSelfCdhPct.Value + 0.05d)
        {
            this.cdhBurstUntil = now.AddSeconds(1.3);
        }

        this.lastSelfCdhPct = self.CritDirectHitPercent;

        if (this.lastSelfDps == null)
        {
            if (self.Dps > 0d)
            {
                this.jobAnimState = JobAnimState.Attack;
                this.jobAnimUpdatedAt = now;
            }
        }
        else if (self.Dps > this.lastSelfDps.Value + 1d)
        {
            this.jobAnimState = JobAnimState.Attack;
            this.jobAnimUpdatedAt = now;
        }
        else if (self.Dps < this.lastSelfDps.Value - 1d)
        {
            this.jobAnimState = JobAnimState.Defend;
            this.jobAnimUpdatedAt = now;
        }

        this.lastSelfDps = self.Dps;
    }

    private JobAnimState GetCurrentJobAnimState()
    {
        if (this.config.TestMode)
        {
            // Demo all 3 states in Test Mode: 2.5s Attack -> 1.8s CDH Burst -> 2.5s Defend.
            var cycle = ImGui.GetTime() % 6.8;
            if (cycle < 2.5) return JobAnimState.Attack;
            if (cycle < 4.3) return JobAnimState.CdhBurst;
            return JobAnimState.Defend;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < this.cdhBurstUntil)
        {
            return JobAnimState.CdhBurst;
        }

        var holdDuration = Math.Max(4.0, this.config.RefreshIntervalSeconds + 2.0);
        if ((now - this.jobAnimUpdatedAt).TotalSeconds > holdDuration)
        {
            return JobAnimState.Idle;
        }

        return this.jobAnimState;
    }

    private void DrawJobSprite(ImDrawListPtr drawList, JobSpriteSet spriteSet, Vector2 barPos, Vector2 barMax, float fillRightX, float minX, float maxRightX)
    {
        var state = GetCurrentJobAnimState();
        var time = ImGui.GetTime();

        IReadOnlyList<ISharedImmediateTexture> frames;
        double frameDuration;
        var jitterX = 0f;
        var scaleMult = 1.18f;

        switch (state)
        {
            case JobAnimState.CdhBurst when spriteSet.CdhFrames.Count > 0:
                frames = spriteSet.CdhFrames;
                frameDuration = 0.14;
                scaleMult = 1.32f;
                break;

            case JobAnimState.Defend when spriteSet.DefendFrames.Count > 0:
                frames = spriteSet.DefendFrames;
                frameDuration = 0.22;
                var defIdx = (int)(time / frameDuration) % frames.Count;
                if (defIdx > 0)
                {
                    jitterX = ((int)(time * 40) % 2 == 0) ? -1f : 0.5f;
                }

                break;

            case JobAnimState.Attack when spriteSet.AttackFrames.Count > 0:
                frames = spriteSet.AttackFrames;
                frameDuration = 0.14;
                break;

            default:
                frames = spriteSet.AttackFrames.Count > 0
                    ? spriteSet.AttackFrames
                    : spriteSet.DefendFrames.Count > 0
                        ? spriteSet.DefendFrames
                        : spriteSet.CdhFrames;
                frameDuration = 10.0;
                break;
        }

        if (frames.Count == 0)
        {
            return;
        }

        var idx = state == JobAnimState.Idle ? 0 : (int)(time / frameDuration) % frames.Count;
        var wrap = frames[idx].GetWrapOrDefault();
        if (wrap == null)
        {
            return;
        }

        var barHeight = barMax.Y - barPos.Y;
        var spriteSize = Math.Clamp(barHeight * scaleMult, 22f, 52f);

        var desiredX = fillRightX - (spriteSize * 0.72f);
        var maxAllowedX = maxRightX - spriteSize - 4f;
        var spriteX = Math.Clamp(desiredX, minX, Math.Max(minX, maxAllowedX)) + jitterX;
        var spriteY = barMax.Y - spriteSize + 1f;

        drawList.AddImage(
            wrap.Handle,
            new Vector2(spriteX, spriteY),
            new Vector2(spriteX + spriteSize, spriteY + spriteSize));
    }

    private void DrawEmptyState()
    {
        string message;
        if (this.config.DataSource == CombatDataSource.NativeStandalone)
        {
            message = this.nativeParser.IsHookActive
                ? "Ready — attack a target to start parsing."
                : $"Native hook error: {this.nativeParser.HookError ?? "unavailable"}";
        }
        else
        {
            message = this.wsClient.State switch
            {
                ConnectionState.Connected => "Waiting for combat data...",
                ConnectionState.Connecting => "Connecting to IINACT / ACT...",
                ConnectionState.Error => $"Disconnected ({this.wsClient.LastError ?? "check IINACT"})",
                _ => "Disconnected. Open /am config or enable Test Mode.",
            };
        }

        ImGui.TextColored(new Vector4(0.68f, 0.72f, 0.80f, 0.85f), message);
    }

    private void DrawCombatantBar(int rank, CombatantData combatant, double topDps)
    {
        var drawList = ImGui.GetWindowDrawList();
        var availWidth = ImGui.GetContentRegionAvail().X;
        var barHeight = Math.Clamp(this.config.BarHeight, 18f, 44f);
        var pos = ImGui.GetCursorScreenPos();
        var maxPos = new Vector2(pos.X + availWidth, pos.Y + barHeight);

        var jobKey = combatant.IsSelf && this.config.TestMode && !string.IsNullOrWhiteSpace(this.config.TestModePreviewJob)
            ? this.config.TestModePreviewJob
            : combatant.Job;
        var jobInfo = JobMeta.Get(jobKey);
        var spriteSet = combatant.IsSelf && this.config.ShowJobAnimations
            ? this.jobSpriteManager.GetForJob(jobKey)
            : null;
        var targetRatio = (float)Math.Clamp(combatant.Dps / topDps, 0.02d, 1d);
        var ratio = targetRatio;
        if (combatant.IsSelf && spriteSet != null)
        {
            var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
            this.smoothedSelfRatio += (targetRatio - this.smoothedSelfRatio) * Math.Min(1f, dt * 8f);
            ratio = this.smoothedSelfRatio;
        }

        // Background track
        drawList.AddRectFilled(
            pos,
            maxPos,
            ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.06f)),
            4f);

        // Filled job-colored bar
        var fillColor = new Vector4(jobInfo.Color.X, jobInfo.Color.Y, jobInfo.Color.Z, this.config.BarOpacity);
        var fillMax = new Vector2(pos.X + (availWidth * ratio), maxPos.Y);
        drawList.AddRectFilled(pos, fillMax, ImGui.ColorConvertFloat4ToU32(fillColor), 4f);

        // Subtle left accent / self border
        if (combatant.IsSelf)
        {
            drawList.AddRect(
                pos,
                maxPos,
                ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.45f)),
                4f,
                ImDrawFlags.None,
                1.2f);
        }

        // Reserve hit area for hover tooltips
        ImGui.Dummy(new Vector2(availWidth, barHeight));
        if (ImGui.IsItemHovered())
        {
            DrawCombatantTooltip(combatant, jobInfo);
        }

        // Content overlay inside the bar
        var textColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0.98f, 0.98f, 1f, 1f));
        var shadowColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.65f));
        var textY = pos.Y + ((barHeight - ImGui.GetTextLineHeight()) * 0.5f);
        var leftX = pos.X + 6f;

        if (this.config.ShowJobIcons)
        {
            var iconSize = barHeight - 6f;
            var iconPos = new Vector2(leftX, pos.Y + 3f);
            var wrap = this.textureProvider.GetFromGameIcon(new GameIconLookup(jobInfo.IconId)).GetWrapOrDefault();
            if (wrap != null)
            {
                drawList.AddImage(wrap.Handle, iconPos, iconPos + new Vector2(iconSize, iconSize));
                leftX += iconSize + 5f;
            }
        }

        var rightStats = BuildRightStats(combatant);
        var rightStatsWidth = ImGui.CalcTextSize(rightStats).X;
        var rightX = maxPos.X - rightStatsWidth - 7f;

        var displayName = this.config.AnonymizeNames
            ? (combatant.IsSelf ? "YOU" : jobInfo.Name)
            : combatant.Name;

        var label = this.config.ShowRankNumbers ? $"{rank}. {displayName}" : displayName;
        var showJobSprite = spriteSet != null;
        var spriteReserve = showJobSprite ? Math.Clamp(barHeight * 1.25f, 22f, 52f) + 6f : 0f;
        var maxNameWidth = Math.Max(30f, rightX - leftX - spriteReserve - 8f);
        label = TruncateText(label, maxNameWidth);

        DrawShadowedText(drawList, new Vector2(leftX, textY), label, textColor, shadowColor);

        if (showJobSprite)
        {
            var labelEndX = leftX + ImGui.CalcTextSize(label).X + 4f;
            DrawJobSprite(drawList, spriteSet!, pos, maxPos, fillMax.X, labelEndX, rightX);
        }

        DrawShadowedText(drawList, new Vector2(rightX, textY), rightStats, textColor, shadowColor);

        if (this.config.BarSpacing > 0f)
        {
            ImGui.Dummy(new Vector2(0f, this.config.BarSpacing));
        }
    }

    private string BuildRightStats(CombatantData c)
    {
        var dps = FormatDps(c.Dps, this.config.RoundDpsToThousands);
        var pct = this.config.ShowDamagePercent ? $"  ({c.DamagePercent:0.0}%)" : string.Empty;
        var critDh = this.config.ShowCritDh ? $"  {c.CritPercent:0}%/{c.DirectHitPercent:0}%" : string.Empty;
        return $"{dps}{pct}{critDh}";
    }

    private static void DrawCombatantTooltip(CombatantData c, JobInfo jobInfo)
    {
        ImGui.BeginTooltip();
        ImGui.Text($"{c.Name} ({jobInfo.Name})");
        ImGui.Separator();
        ImGui.Text($"DPS: {c.Dps:N1}");
        ImGui.Text($"Total Damage: {c.Damage:N0} ({c.DamagePercent:0.0}%)");
        ImGui.Text($"Crit: {c.CritPercent:0.0}%  |  DH: {c.DirectHitPercent:0.0}%  |  CDH: {c.CritDirectHitPercent:0.0}%");
        if (!string.IsNullOrWhiteSpace(c.MaxHit))
        {
            ImGui.Text($"Max Hit: {c.MaxHit}");
        }

        if (c.Deaths > 0)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.35f, 0.35f, 1f), $"Deaths: {c.Deaths}");
        }

        ImGui.EndTooltip();
    }

    private static void DrawShadowedText(ImDrawListPtr drawList, Vector2 pos, string text, uint color, uint shadow)
    {
        drawList.AddText(pos + new Vector2(1f, 1f), shadow, text);
        drawList.AddText(pos, color, text);
    }

    private static string FormatDps(double dps, bool roundToThousands)
    {
        if (roundToThousands)
        {
            if (dps <= 0d)
            {
                return "0k";
            }

            var thousands = (long)Math.Floor(dps / 1000d);
            return thousands <= 0
                ? "<1k"
                : $"{thousands.ToString("N0", CultureInfo.InvariantCulture)}k";
        }

        if (dps >= 100_000)
        {
            return (dps / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        }

        return dps.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string TruncateText(string text, float maxWidth)
    {
        if (ImGui.CalcTextSize(text).X <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "...";
        for (var len = text.Length - 1; len > 0; len--)
        {
            var candidate = text[..len] + ellipsis;
            if (ImGui.CalcTextSize(candidate).X <= maxWidth)
            {
                return candidate;
            }
        }

        return ellipsis;
    }
}

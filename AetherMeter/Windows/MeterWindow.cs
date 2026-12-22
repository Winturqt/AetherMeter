using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AetherMeter.Data;
using AetherMeter.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using LuminaTerritory = Lumina.Excel.Sheets.TerritoryType;

namespace AetherMeter.Windows;

public sealed class MeterWindow : Window
{
    private readonly Configuration config;
    private readonly NativeCombatParser nativeParser;
    private readonly OverlayWebSocketClient wsClient;
    private readonly JobSpriteManager jobSpriteManager;
    private readonly DeathRecapTracker deathRecapTracker;
    private readonly EncounterHistoryStore historyStore;
    private readonly ICondition condition;
    private readonly IClientState clientState;
    private readonly ExcelSheet<LuminaTerritory>? territorySheet;
    private readonly ITextureProvider textureProvider;
    private readonly Action openConfigAction;
    private readonly Action resetEncounterAction;
    private readonly Action<string, string, bool, IReadOnlyList<DeathRecord>?, int?> openDeathRecapAction;
    private readonly EncounterData mockEncounter = MockEncounterFactory.CreateSample();
    private EncounterData? cachedEncounter;
    private EncounterData? lastLiveEnrichedEncounter;
    private HistoricalEncounter? activeHistoricalEntry;
    private int? selectedHistoryPullNumber;
    private DateTimeOffset lastRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset lastSeenLocalDamageAt = DateTimeOffset.MinValue;
    private DateTimeOffset lastSeenLocalCdhAt = DateTimeOffset.MinValue;
    private CombatDataSource lastDataSource;
    private double? lastSelfCdhPct;
    private DateTimeOffset cdhBurstUntil = DateTimeOffset.MinValue;
    private float smoothedSelfRatio = 1f;

    public MeterWindow(
        Configuration config,
        NativeCombatParser nativeParser,
        OverlayWebSocketClient wsClient,
        JobSpriteManager jobSpriteManager,
        DeathRecapTracker deathRecapTracker,
        EncounterHistoryStore historyStore,
        ICondition condition,
        IClientState clientState,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        Action openConfigAction,
        Action resetEncounterAction,
        Action<string, string, bool, IReadOnlyList<DeathRecord>?, int?> openDeathRecapAction)
        : base("AetherMeter###AetherMeterMain")
    {
        this.config = config;
        this.nativeParser = nativeParser;
        this.wsClient = wsClient;
        this.jobSpriteManager = jobSpriteManager;
        this.deathRecapTracker = deathRecapTracker;
        this.historyStore = historyStore;
        this.condition = condition;
        this.clientState = clientState;
        this.territorySheet = dataManager.GetExcelSheet<LuminaTerritory>();
        this.textureProvider = textureProvider;
        this.openConfigAction = openConfigAction;
        this.resetEncounterAction = resetEncounterAction;
        this.openDeathRecapAction = openDeathRecapAction;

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

        if (this.config.HideInSanctuaries && !this.config.TestMode && IsInSanctuaryTerritory())
        {
            var inCombat = this.condition[ConditionFlag.InCombat];
            var recentDummyHit = (DateTimeOffset.UtcNow - this.nativeParser.LastLocalPlayerDamageAt).TotalSeconds < 30.0;
            var activeEncounter = this.cachedEncounter is { IsActive: true };
            if (!inCombat && !recentDummyHit && !activeEncounter)
            {
                return false;
            }
        }

        return true;
    }

    private bool IsInSanctuaryTerritory()
    {
        if (this.territorySheet == null)
        {
            return false;
        }

        var territoryId = this.clientState.TerritoryType;
        if (territoryId == 0 || !this.territorySheet.TryGetRow(territoryId, out var row))
        {
            return false;
        }

        // 0 = Town/City, 13 = Housing Ward, 14 = Indoor Housing/Apartment/FC Room, 23 = Gold Saucer, 27 = Inn Room
        return row.TerritoryIntendedUse.RowId is 0 or 13 or 14 or 23 or 27;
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

        var theme = ThemePresets.Get(this.config.Theme);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, theme.BorderSize);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 7f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(theme.WindowBgRgb.X, theme.WindowBgRgb.Y, theme.WindowBgRgb.Z, this.config.WindowOpacity));
        ImGui.PushStyleColor(ImGuiCol.Border, theme.BorderColor);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(3);
    }

    public void ArchiveCurrentBeforeReset()
    {
        if (this.lastLiveEnrichedEncounter != null)
        {
            this.historyStore.Archive(this.lastLiveEnrichedEncounter, this.deathRecapTracker.SnapshotAllDeaths());
            this.lastLiveEnrichedEncounter = null;
        }
    }

    public void InvalidateCache()
    {
        this.cachedEncounter = null;
        this.lastLiveEnrichedEncounter = null;
        this.selectedHistoryPullNumber = null;
        this.lastRefresh = DateTimeOffset.MinValue;
        this.lastSelfCdhPct = null;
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
            if (latestLocalDamage > this.lastSeenLocalDamageAt && this.selectedHistoryPullNumber != null)
            {
                // Auto-return to Live when a new attack lands while browsing history.
                this.selectedHistoryPullNumber = null;
            }

            this.lastSeenLocalDamageAt = latestLocalDamage;
        }

        var liveEncounter = GetDisplayEncounter();
        var encounter = ResolveSelectedEncounter(liveEncounter);

        if (ImGui.BeginPopupContextWindow("AetherMeterContextMenu"))
        {
            if (ImGui.MenuItem("Settings (/am config)"))
            {
                this.openConfigAction();
            }

            if (ImGui.BeginMenu("Metric Mode"))
            {
                if (ImGui.MenuItem("DPS (Raw)", string.Empty, this.config.MetricMode == DpsMetricMode.Dps))
                {
                    this.config.MetricMode = DpsMetricMode.Dps;
                    this.config.Save();
                }

                if (ImGui.MenuItem("rDPS (Raid Est.)", string.Empty, this.config.MetricMode == DpsMetricMode.Rdps))
                {
                    this.config.MetricMode = DpsMetricMode.Rdps;
                    this.config.Save();
                }

                if (ImGui.MenuItem("aDPS (Adjusted)", string.Empty, this.config.MetricMode == DpsMetricMode.Adps))
                {
                    this.config.MetricMode = DpsMetricMode.Adps;
                    this.config.Save();
                }

                ImGui.EndMenu();
            }

            if (ImGui.MenuItem("Personal Mode (Self Only)", string.Empty, this.config.ShowSelfOnly))
            {
                this.config.ShowSelfOnly = !this.config.ShowSelfOnly;
                this.config.Save();
            }

            if (ImGui.MenuItem("Reset Encounter (/am reset)"))
            {
                this.resetEncounterAction();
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

        var mode = this.config.MetricMode;
        var sorted = new List<CombatantData>(encounter.Combatants.Count);
        var isHistorical = this.selectedHistoryPullNumber != null;
        var appliedNativeRatios = false;
        double rawDpsSum = 0d;
        double rdpsSum = 0d;

        for (var i = 0; i < encounter.Combatants.Count; i++)
        {
            var c = encounter.Combatants[i];
            if (!isHistorical &&
                !this.config.TestMode &&
                this.config.DataSource == CombatDataSource.OverlayWebSocket &&
                Math.Abs(c.Rdps - c.Dps) < 0.01d &&
                Math.Abs(c.Adps - c.Dps) < 0.01d)
            {
                var (rdpsRatio, adpsRatio, hasData) = this.nativeParser.GetLiveBuffRatios(c.Name, c.IsSelf);
                if (hasData)
                {
                    appliedNativeRatios = true;
                    c = c with
                    {
                        Rdps = Math.Max(0d, c.Dps * rdpsRatio),
                        Adps = Math.Max(0d, c.Dps * adpsRatio),
                    };
                }
            }

            rawDpsSum += Math.Max(0d, c.Dps);
            rdpsSum += Math.Max(0d, c.Rdps);
            sorted.Add(c);
        }

        // Preserve strict party rDPS conservation (sum of rDPS == sum of raw DPS) when scaling IINACT data.
        if (appliedNativeRatios && rawDpsSum > 0d && rdpsSum > 0d && Math.Abs(rdpsSum - rawDpsSum) > 0.5d)
        {
            var norm = rawDpsSum / rdpsSum;
            for (var i = 0; i < sorted.Count; i++)
            {
                sorted[i] = sorted[i] with { Rdps = sorted[i].Rdps * norm };
            }
        }

        if (!isHistorical && !this.config.TestMode && encounter.TotalDamage > 0 && sorted.Count > 0)
        {
            var resolvedTitle = ResolveEncounterTitle(encounter.Title);
            this.lastLiveEnrichedEncounter = encounter with
            {
                Title = resolvedTitle,
                Combatants = sorted.ToArray(),
            };
        }

        double totalMetricSum = 0d;
        for (var i = 0; i < sorted.Count; i++)
        {
            totalMetricSum += Math.Max(0d, sorted[i].GetMetricValue(mode));
        }

        sorted.Sort((a, b) => b.GetMetricValue(mode).CompareTo(a.GetMetricValue(mode)));

        if (this.config.ShowSelfOnly)
        {
            var selfIndex = -1;
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i].IsSelf)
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

            var self = sorted[selfIndex];
            DrawCombatantBar(selfIndex + 1, self, Math.Max(self.GetMetricValue(mode), 1d), totalMetricSum, mode);
            return;
        }

        var maxRows = Math.Clamp(this.config.MaxCombatants, 1, 24);
        var count = Math.Min(maxRows, sorted.Count);
        var topDps = Math.Max(sorted[0].GetMetricValue(mode), 1d);

        for (var i = 0; i < count; i++)
        {
            DrawCombatantBar(i + 1, sorted[i], topDps, totalMetricSum, mode);
        }
    }

    private void DrawHeader(EncounterData? encounter)
    {
        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var availWidth = ImGui.GetContentRegionAvail().X;
        var lineHeight = ImGui.GetTextLineHeight();

        // Status indicator dot
        var isViewingHistory = this.selectedHistoryPullNumber != null;
        var dotColor = isViewingHistory
            ? new Vector4(0.55f, 0.65f, 0.98f, 1f)
            : this.config.TestMode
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

        var rawTitle = encounter?.Title ?? "AetherMeter";
        var title = encounter != null && !this.config.TestMode && !isViewingHistory
            ? ResolveEncounterTitle(rawTitle)
            : rawTitle;
        var duration = encounter?.Duration ?? "00:00";
        var totalDpsText = encounter != null && encounter.EncounterDps > 0
            ? FormatDps(encounter.EncounterDps, this.config.RoundDpsToThousands)
            : (this.config.RoundDpsToThousands ? "0k" : "0");

        var rightText = $"{duration}  |  {totalDpsText}";
        var rightTextWidth = ImGui.CalcTextSize(rightText).X;
        var framePadX = ImGui.GetStyle().FramePadding.X * 2f;
        var metricLabel = GetMetricShortLabel(this.config.MetricMode);
        var metricBtnWidth = Math.Max(30f, ImGui.CalcTextSize(metricLabel).X + framePadX);
        var cfgBtnWidth = Math.Max(18f, ImGui.CalcTextSize("*").X + framePadX);
        var resetBtnWidth = Math.Max(18f, ImGui.CalcTextSize("R").X + framePadX);
        var showReset = !this.config.TestMode;
        var showClear = !this.config.TestMode;
        var clearBtnWidth = ImGui.CalcTextSize("x").X + 6f;
        var clearBtnReserve = showClear ? clearBtnWidth + 4f : 0f;
        var buttonGap = 4f;
        var buttonReserve = (showReset ? resetBtnWidth + buttonGap : 0f)
            + metricBtnWidth + cfgBtnWidth + (buttonGap * 2f) + 4f;
        var contentRight = ImGui.GetWindowContentRegionMax().X;
        var maxTitleWidth = Math.Max(24f, availWidth - rightTextWidth - buttonReserve - clearBtnReserve - 20f);

        var theme = ThemePresets.Get(this.config.Theme);
        var titlePrefix = isViewingHistory ? $"#{this.selectedHistoryPullNumber} " : string.Empty;
        var clippedTitle = TruncateText(titlePrefix + title, Math.Max(24f, maxTitleWidth));

        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.12f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.20f));
        ImGui.PushStyleColor(ImGuiCol.Text, theme.HeaderText);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2f, 0f));

        if (ImGui.Button($"{clippedTitle}##AetherMeterHistoryBtn"))
        {
            ImGui.OpenPopup("AetherMeterHistoryPopup");
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip($"Switch between Live and previous encounters ({this.historyStore.Count} saved)");
        }

        ImGui.PopStyleVar(1);
        ImGui.PopStyleColor(4);

        if (showClear)
        {
            ImGui.SameLine(0f, 3f);
            var hasHistory = this.historyStore.Count > 0;
            var clearTextCol = hasHistory
                ? new Vector4(theme.SubtleText.X, theme.SubtleText.Y, theme.SubtleText.Z, 0.85f)
                : new Vector4(theme.SubtleText.X, theme.SubtleText.Y, theme.SubtleText.Z, 0.40f);
            ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.92f, 0.28f, 0.30f, 0.24f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.92f, 0.28f, 0.30f, 0.38f));
            ImGui.PushStyleColor(ImGuiCol.Text, clearTextCol);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(3f, 0f));

            if (ImGui.Button("x##AetherMeterClearHistory"))
            {
                this.historyStore.Clear();
                this.selectedHistoryPullNumber = null;
                this.activeHistoricalEntry = null;
            }

            if (ImGui.IsItemHovered())
            {
                var countNote = hasHistory ? $" ({this.historyStore.Count} saved)" : string.Empty;
                ImGui.SetTooltip($"Clear Encounters{countNote}");
            }

            ImGui.PopStyleVar(1);
            ImGui.PopStyleColor(4);
        }

        DrawHistoryPopup();

        var rightStartX = contentRight - rightTextWidth - buttonReserve;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX() + 6f, rightStartX));
        ImGui.TextColored(theme.SubtleText, rightText);

        ImGui.PushStyleColor(ImGuiCol.Button, theme.ButtonBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.16f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.24f));

        var cfgX = contentRight - cfgBtnWidth;
        var nextLeftX = cfgX;

        if (showReset)
        {
            nextLeftX -= buttonGap + resetBtnWidth;
            ImGui.SameLine(nextLeftX);
            if (ImGui.SmallButton("R##AetherMeterReset"))
            {
                this.resetEncounterAction();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Reset Encounter (/am reset)");
            }
        }

        nextLeftX -= buttonGap + metricBtnWidth;
        ImGui.SameLine(nextLeftX);
        if (ImGui.SmallButton($"{metricLabel}##AetherMeterMetric"))
        {
            this.config.MetricMode = (DpsMetricMode)(((int)this.config.MetricMode + 1) % 3);
            this.config.Save();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Click to cycle metric: DPS -> rDPS -> aDPS (/am mode)");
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
            ImGui.ColorConvertFloat4ToU32(theme.Separator));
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
            var next = this.config.DataSource == CombatDataSource.NativeStandalone
                ? this.nativeParser.GetSnapshot()
                : this.wsClient.CurrentEncounter;

            // Detect when a new encounter begins (damage or duration dropped/reset) and archive the previous pull!
            if (this.lastLiveEnrichedEncounter != null &&
                next != null &&
                (next.TotalDamage < this.lastLiveEnrichedEncounter.TotalDamage ||
                 next.DurationSeconds < this.lastLiveEnrichedEncounter.DurationSeconds))
            {
                this.historyStore.Archive(this.lastLiveEnrichedEncounter, this.deathRecapTracker.SnapshotAllDeaths());
                this.lastLiveEnrichedEncounter = null;
            }
            else if (this.lastLiveEnrichedEncounter != null && next == null)
            {
                this.historyStore.Archive(this.lastLiveEnrichedEncounter, this.deathRecapTracker.SnapshotAllDeaths());
                this.lastLiveEnrichedEncounter = null;
            }

            this.cachedEncounter = next;
            this.lastRefresh = now;
            UpdateJobAnimStateFromEncounter(this.cachedEncounter, now);
        }

        return this.cachedEncounter;
    }

    private string ResolveEncounterTitle(string? rawTitle)
    {
        var isDungeon = false;
        string? dutyName = null;
        string? placeName = null;

        if (this.territorySheet != null)
        {
            var territoryId = this.clientState.TerritoryType;
            if (territoryId != 0 && this.territorySheet.TryGetRow(territoryId, out var row))
            {
                var cfc = row.ContentFinderCondition.ValueNullable;
                // ContentType 2 = Dungeons, TerritoryIntendedUse 3 = Dungeon instance.
                isDungeon = cfc?.ContentType.RowId == 2 || row.TerritoryIntendedUse.RowId == 3;
                dutyName = cfc?.Name.ExtractText();
                placeName = row.PlaceName.ValueNullable?.Name.ExtractText();
            }
        }

        // Dungeons: always label by the dungeon name rather than trash mobs.
        if (isDungeon)
        {
            if (!string.IsNullOrWhiteSpace(dutyName))
            {
                return dutyName;
            }

            if (!string.IsNullOrWhiteSpace(placeName))
            {
                return placeName;
            }
        }

        // Savage raids, Extremes, Ultimates, Trials, Normal/Alliance Raids, and overworld:
        // default to the boss / most-damaged target name.
        var bossOrTarget = this.nativeParser.PrimaryTargetName;
        if (!string.IsNullOrWhiteSpace(bossOrTarget))
        {
            return bossOrTarget;
        }

        if (!string.IsNullOrWhiteSpace(rawTitle) &&
            !string.Equals(rawTitle.Trim(), "Encounter", StringComparison.OrdinalIgnoreCase))
        {
            return rawTitle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(dutyName))
        {
            return dutyName;
        }

        if (!string.IsNullOrWhiteSpace(placeName))
        {
            return placeName;
        }

        return "Encounter";
    }

    private EncounterData? ResolveSelectedEncounter(EncounterData? liveEncounter)
    {
        if (this.config.TestMode || this.selectedHistoryPullNumber == null)
        {
            this.activeHistoricalEntry = null;
            return liveEncounter;
        }

        var items = this.historyStore.GetAll();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].PullNumber == this.selectedHistoryPullNumber.Value)
            {
                this.activeHistoricalEntry = items[i];
                return items[i].Encounter;
            }
        }

        this.activeHistoricalEntry = null;
        this.selectedHistoryPullNumber = null;
        return liveEncounter;
    }

    private void DrawHistoryPopup()
    {
        if (!ImGui.BeginPopup("AetherMeterHistoryPopup"))
        {
            return;
        }

        var isLive = this.selectedHistoryPullNumber == null;
        var liveLabel = this.cachedEncounter != null
            ? $"Live — {ResolveEncounterTitle(this.cachedEncounter.Title)} ({this.cachedEncounter.Duration})"
            : "Live (Current Encounter)";

        if (ImGui.Selectable(liveLabel, isLive))
        {
            this.selectedHistoryPullNumber = null;
        }

        var entries = this.historyStore.GetAll();
        if (entries.Count > 0)
        {
            ImGui.Separator();
            for (var i = 0; i < entries.Count; i++)
            {
                var h = entries[i];
                var timeStr = h.RecordedAt.ToLocalTime().ToString("HH:mm");
                var dpsStr = FormatDps(h.Encounter.EncounterDps, this.config.RoundDpsToThousands);
                var label = $"#{h.PullNumber}  {h.Encounter.Title}  ({h.Encounter.Duration} | {dpsStr})  [{timeStr}]##Hist{h.PullNumber}";
                var selected = this.selectedHistoryPullNumber == h.PullNumber;
                if (ImGui.Selectable(label, selected))
                {
                    this.selectedHistoryPullNumber = h.PullNumber;
                }
            }

            ImGui.Separator();
            if (ImGui.Selectable("Clear History"))
            {
                this.historyStore.Clear();
                this.selectedHistoryPullNumber = null;
            }
        }
        else
        {
            ImGui.Separator();
            ImGui.TextColored(new Vector4(0.65f, 0.70f, 0.78f, 0.85f), "No previous encounters yet.");
        }

        ImGui.EndPopup();
    }

    private void UpdateJobAnimStateFromEncounter(EncounterData? encounter, DateTimeOffset now)
    {
        if (encounter == null)
        {
            this.lastSelfCdhPct = null;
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
    }

    private JobAnimState GetJobAnimStateForCombatant(CombatantData combatant, int rank)
    {
        if (this.config.TestMode)
        {
            // Demo all 3 states in Test Mode, staggered slightly per rank so party members don't move in unison.
            var cycle = (ImGui.GetTime() + ((rank - 1) * 0.65)) % 6.8;
            if (cycle < 2.5) return JobAnimState.Attack;
            if (cycle < 4.3) return JobAnimState.CdhBurst;
            return JobAnimState.Defend;
        }

        var now = DateTimeOffset.UtcNow;
        if (combatant.IsSelf)
        {
            if (now < this.cdhBurstUntil)
            {
                return JobAnimState.CdhBurst;
            }
        }

        var (lastAction, lastCdh) = this.nativeParser.GetPlayerAnimTimings(combatant.Name, combatant.IsSelf);
        if (!combatant.IsSelf && lastCdh != DateTimeOffset.MinValue && (now - lastCdh).TotalSeconds < 1.3d)
        {
            return JobAnimState.CdhBurst;
        }

        if (lastAction == DateTimeOffset.MinValue)
        {
            return this.condition[ConditionFlag.InCombat] ? JobAnimState.Defend : JobAnimState.Idle;
        }

        var secondsSinceAction = (now - lastAction).TotalSeconds;
        if (secondsSinceAction < 7.0d)
        {
            return JobAnimState.Attack;
        }

        if (this.condition[ConditionFlag.InCombat] || (this.cachedEncounter is { IsActive: true }))
        {
            return JobAnimState.Defend;
        }

        return JobAnimState.Idle;
    }

    private void DrawJobSprite(ImDrawListPtr drawList, JobSpriteSet spriteSet, CombatantData combatant, int rank, Vector2 barPos, Vector2 barMax, float fillRightX, float minX, float maxRightX)
    {
        var state = GetJobAnimStateForCombatant(combatant, rank);
        var time = ImGui.GetTime() + ((rank - 1) * 0.17);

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

    private void DrawCombatantBar(int rank, CombatantData combatant, double topDps, double totalMetricSum, DpsMetricMode metricMode)
    {
        var drawList = ImGui.GetWindowDrawList();
        var availWidth = ImGui.GetContentRegionAvail().X;
        var barHeight = Math.Clamp(this.config.BarHeight, 18f, 44f);
        var pos = ImGui.GetCursorScreenPos();
        var maxPos = new Vector2(pos.X + availWidth, pos.Y + barHeight);

        var theme = ThemePresets.Get(this.config.Theme);
        var jobKey = combatant.IsSelf && this.config.TestMode && !string.IsNullOrWhiteSpace(this.config.TestModePreviewJob)
            ? this.config.TestModePreviewJob
            : combatant.Job;
        var jobInfo = JobMeta.Get(jobKey);
        var allowSprite = this.config.ShowJobAnimations && (combatant.IsSelf || this.config.ShowPartyJobAnimations);
        var spriteSet = allowSprite ? this.jobSpriteManager.GetForJob(jobKey) : null;
        var displayedDps = combatant.GetMetricValue(metricMode);
        var targetRatio = (float)Math.Clamp(displayedDps / topDps, 0.02d, 1d);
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
            ImGui.ColorConvertFloat4ToU32(theme.BarTrack),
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
                ImGui.ColorConvertFloat4ToU32(theme.SelfBorder),
                4f,
                ImDrawFlags.None,
                1.2f);
        }

        // Reserve hit area for hover tooltips (and save cursor for optional Death Recap button)
        var rowStartCursor = ImGui.GetCursorPos();
        ImGui.Dummy(new Vector2(availWidth, barHeight));
        var rowHovered = ImGui.IsItemHovered();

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

        if (rank == 1 && this.config.ShowTopDpsCrown)
        {
            var crownSize = Math.Clamp(barHeight * 0.58f, 11f, 18f);
            var crownPos = new Vector2(leftX, pos.Y + ((barHeight - crownSize) * 0.5f));
            DrawPixelCrown(drawList, crownPos, crownSize);
            leftX += crownSize + 4f;
        }

        var rightStats = BuildRightStats(combatant, metricMode, totalMetricSum);
        var rightStatsWidth = ImGui.CalcTextSize(rightStats).X;
        var rightX = maxPos.X - rightStatsWidth - 7f;

        // Clickable Death Recap button when the player has deaths
        IReadOnlyList<DeathRecord>? historicalDeaths = null;
        var historicalEntry = this.activeHistoricalEntry;
        if (historicalEntry != null)
        {
            if (historicalEntry.DeathsByPlayer.TryGetValue(combatant.Name, out var foundHist))
            {
                historicalDeaths = foundHist;
            }
            else if (combatant.IsSelf)
            {
                foreach (var (_, list) in historicalEntry.DeathsByPlayer)
                {
                    if (list.Count > 0 && string.Equals(list[0].Job, combatant.Job, StringComparison.OrdinalIgnoreCase))
                    {
                        historicalDeaths = list;
                        break;
                    }
                }
            }
        }

        var trackedDeaths = this.config.TestMode
            ? combatant.Deaths
            : historicalEntry != null
                ? Math.Max(combatant.Deaths, historicalDeaths?.Count ?? 0)
                : Math.Max(combatant.Deaths, this.deathRecapTracker.GetDeathCount(combatant.Name, combatant.IsSelf));

        var contentRightLimit = rightX;
        var deathBtnHovered = false;
        if (trackedDeaths > 0)
        {
            var deathLabel = $"D:{trackedDeaths}";
            var deathBtnWidth = ImGui.CalcTextSize(deathLabel).X + (ImGui.GetStyle().FramePadding.X * 2f) + 2f;
            var deathBtnHeight = ImGui.GetTextLineHeight() + 2f;
            var deathBtnScreenX = rightX - deathBtnWidth - 6f;
            var deathBtnScreenY = pos.Y + ((barHeight - deathBtnHeight) * 0.5f);

            var savedCursor = ImGui.GetCursorPos();
            ImGui.SetCursorScreenPos(new Vector2(deathBtnScreenX, deathBtnScreenY));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.16f, 0.20f, 0.85f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.92f, 0.22f, 0.26f, 0.95f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.65f, 0.12f, 0.16f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3f);

            if (ImGui.SmallButton($"{deathLabel}##DeathRecap_{rank}_{combatant.Name}"))
            {
                this.openDeathRecapAction(
                    combatant.Name,
                    combatant.Job,
                    combatant.IsSelf,
                    historicalEntry != null ? (historicalDeaths ?? Array.Empty<DeathRecord>()) : null,
                    historicalEntry?.PullNumber);
            }

            if (ImGui.IsItemHovered())
            {
                deathBtnHovered = true;
                ImGui.SetTooltip($"{trackedDeaths} death(s) — Click to view last 10s Death Recap");
            }

            ImGui.PopStyleVar(1);
            ImGui.PopStyleColor(3);
            ImGui.SetCursorPos(savedCursor);

            contentRightLimit = deathBtnScreenX - 4f;
        }

        if (rowHovered && !deathBtnHovered)
        {
            DrawCombatantTooltip(combatant, jobInfo);
        }

        var displayName = this.config.AnonymizeNames
            ? (combatant.IsSelf ? "YOU" : jobInfo.Name)
            : combatant.Name;

        var label = this.config.ShowRankNumbers ? $"{rank}. {displayName}" : displayName;
        var showJobSprite = spriteSet != null;
        var spriteReserve = showJobSprite ? Math.Clamp(barHeight * 1.25f, 22f, 52f) + 6f : 0f;
        var maxNameWidth = Math.Max(26f, contentRightLimit - leftX - spriteReserve - 8f);
        label = TruncateText(label, maxNameWidth);

        DrawShadowedText(drawList, new Vector2(leftX, textY), label, textColor, shadowColor);

        if (showJobSprite)
        {
            var labelEndX = leftX + ImGui.CalcTextSize(label).X + 4f;
            DrawJobSprite(drawList, spriteSet!, combatant, rank, pos, maxPos, fillMax.X, labelEndX, contentRightLimit);
        }

        DrawShadowedText(drawList, new Vector2(rightX, textY), rightStats, textColor, shadowColor);

        if (this.config.BarSpacing > 0f)
        {
            ImGui.Dummy(new Vector2(0f, this.config.BarSpacing));
        }
    }

    private static void DrawPixelCrown(ImDrawListPtr drawList, Vector2 origin, float size)
    {
        // Crisp 7x5 pixel-art golden crown with ruby & sapphire jewels
        var px = size / 7f;
        var yOff = (size - (5f * px)) * 0.5f;
        var gold = ImGui.ColorConvertFloat4ToU32(new Vector4(1.00f, 0.84f, 0.22f, 1f));
        var bright = ImGui.ColorConvertFloat4ToU32(new Vector4(1.00f, 0.95f, 0.60f, 1f));
        var shade = ImGui.ColorConvertFloat4ToU32(new Vector4(0.76f, 0.54f, 0.08f, 1f));
        var ruby = ImGui.ColorConvertFloat4ToU32(new Vector4(0.95f, 0.20f, 0.28f, 1f));
        var outline = ImGui.ColorConvertFloat4ToU32(new Vector4(0.18f, 0.12f, 0.04f, 0.95f));

        void Plot(int gx, int gy, uint col)
        {
            var p0 = new Vector2(origin.X + (gx * px), origin.Y + yOff + (gy * px));
            drawList.AddRectFilled(p0, p0 + new Vector2(px + 0.4f, px + 0.4f), col);
        }

        // Base outline shadow
        drawList.AddRectFilled(
            new Vector2(origin.X - 0.5f, origin.Y + yOff + (4f * px)),
            new Vector2(origin.X + (7f * px) + 0.5f, origin.Y + yOff + (5f * px) + 0.8f),
            outline);

        // Crown peaks (row 0 & 1)
        Plot(0, 0, bright); Plot(3, 0, bright); Plot(6, 0, bright);
        Plot(0, 1, gold);   Plot(1, 1, gold);   Plot(3, 1, gold); Plot(5, 1, gold); Plot(6, 1, gold);
        // Body (row 2 & 3)
        for (var x = 0; x < 7; x++) Plot(x, 2, gold);
        Plot(0, 3, gold); Plot(1, 3, gold); Plot(2, 3, gold); Plot(3, 3, ruby); Plot(4, 3, gold); Plot(5, 3, gold); Plot(6, 3, gold);
        // Band (row 4)
        for (var x = 0; x < 7; x++) Plot(x, 4, shade);
    }

    private string BuildRightStats(CombatantData c, DpsMetricMode metricMode, double totalMetricSum)
    {
        var metricVal = c.GetMetricValue(metricMode);
        var dps = FormatDps(metricVal, this.config.RoundDpsToThousands);
        var sharePct = metricMode == DpsMetricMode.Dps
            ? c.DamagePercent
            : (totalMetricSum > 0d ? (metricVal * 100d) / totalMetricSum : 0d);
        var pct = this.config.ShowDamagePercent ? $"  ({sharePct:0.0}%)" : string.Empty;
        var critDh = this.config.ShowCritDh ? $"  {c.CritPercent:0}%/{c.DirectHitPercent:0}%" : string.Empty;
        return $"{dps}{pct}{critDh}";
    }

    private static string GetMetricShortLabel(DpsMetricMode mode) => mode switch
    {
        DpsMetricMode.Rdps => "rDPS",
        DpsMetricMode.Adps => "aDPS",
        _ => "DPS",
    };

    private static void DrawCombatantTooltip(CombatantData c, JobInfo jobInfo)
    {
        ImGui.BeginTooltip();
        ImGui.Text($"{c.Name} ({jobInfo.Name})");
        ImGui.Separator();
        ImGui.Text($"DPS: {c.Dps:N1}  |  rDPS: {c.Rdps:N1}  |  aDPS: {c.Adps:N1}");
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

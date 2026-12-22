using System;
using System.Diagnostics;
using System.Numerics;
using AetherMeter.Data;
using AetherMeter.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherMeter.Windows;

public sealed class ConfigWindow : Window
{
    private readonly Configuration config;
    private readonly NativeCombatParser nativeParser;
    private readonly OverlayWebSocketClient wsClient;
    private readonly JobSpriteManager jobSpriteManager;
    private readonly CactbotOverlayManager cactbotManager;
    private readonly Action resetEncounterAction;

    public ConfigWindow(
        Configuration config,
        NativeCombatParser nativeParser,
        OverlayWebSocketClient wsClient,
        JobSpriteManager jobSpriteManager,
        CactbotOverlayManager cactbotManager,
        Action resetEncounterAction)
        : base("AetherMeter Settings###AetherMeterConfig")
    {
        this.config = config;
        this.nativeParser = nativeParser;
        this.wsClient = wsClient;
        this.jobSpriteManager = jobSpriteManager;
        this.cactbotManager = cactbotManager;
        this.resetEncounterAction = resetEncounterAction;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(400, 360),
            MaximumSize = new Vector2(680, 740),
        };

        this.Size = new Vector2(460, 440);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("AetherMeterConfigTabs"))
        {
            return;
        }

        if (ImGui.BeginTabItem("General"))
        {
            DrawGeneralTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Appearance"))
        {
            DrawAppearanceTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Data Source"))
        {
            DrawDataSourceTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Cactbot"))
        {
            DrawCactbotTab();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void DrawGeneralTab()
    {
        var changed = false;

        var showMeter = this.config.ShowMeter;
        if (ImGui.Checkbox("Show DPS Meter", ref showMeter))
        {
            this.config.ShowMeter = showMeter;
            changed = true;
        }

        var showSelfOnly = this.config.ShowSelfOnly;
        if (ImGui.Checkbox("Show Only Myself (Personal Mode)", ref showSelfOnly))
        {
            this.config.ShowSelfOnly = showSelfOnly;
            changed = true;
        }

        var metricLabel = this.config.MetricMode switch
        {
            DpsMetricMode.Rdps => "rDPS (Estimated Raid DPS)",
            DpsMetricMode.Adps => "aDPS (Adjusted DPS)",
            _ => "DPS (Raw DPS)",
        };
        ImGui.SetNextItemWidth(220f);
        if (ImGui.BeginCombo("Displayed Metric", metricLabel))
        {
            if (ImGui.Selectable("DPS (Raw DPS)", this.config.MetricMode == DpsMetricMode.Dps))
            {
                this.config.MetricMode = DpsMetricMode.Dps;
                changed = true;
            }

            if (ImGui.Selectable("rDPS (Estimated Raid DPS)", this.config.MetricMode == DpsMetricMode.Rdps))
            {
                this.config.MetricMode = DpsMetricMode.Rdps;
                changed = true;
            }

            if (ImGui.Selectable("aDPS (Adjusted DPS)", this.config.MetricMode == DpsMetricMode.Adps))
            {
                this.config.MetricMode = DpsMetricMode.Adps;
                changed = true;
            }

            ImGui.EndCombo();
        }

        var testMode = this.config.TestMode;
        if (ImGui.Checkbox("Test Mode (Show Sample 8-Player Raid Data)", ref testMode))
        {
            this.config.TestMode = testMode;
            changed = true;
        }

        ImGui.Separator();

        var lockWindow = this.config.LockWindow;
        if (ImGui.Checkbox("Lock Window Position & Size", ref lockWindow))
        {
            this.config.LockWindow = lockWindow;
            changed = true;
        }

        var hideOutOfCombat = this.config.HideOutOfCombat;
        if (ImGui.Checkbox("Hide Out of Combat", ref hideOutOfCombat))
        {
            this.config.HideOutOfCombat = hideOutOfCombat;
            changed = true;
        }

        var hideInCutscenes = this.config.HideInCutscenes;
        if (ImGui.Checkbox("Hide During Cutscenes", ref hideInCutscenes))
        {
            this.config.HideInCutscenes = hideInCutscenes;
            changed = true;
        }

        var hideInSanctuaries = this.config.HideInSanctuaries;
        if (ImGui.Checkbox("Hide in Sanctuaries / Cities / Housing", ref hideInSanctuaries))
        {
            this.config.HideInSanctuaries = hideInSanctuaries;
            changed = true;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Automatically hides the meter in towns and housing, and reappears in duties or when hitting a striking dummy.");
        }

        var anonymize = this.config.AnonymizeNames;
        if (ImGui.Checkbox("Anonymize Party Member Names", ref anonymize))
        {
            this.config.AnonymizeNames = anonymize;
            changed = true;
        }

        ImGui.Spacing();

        var refreshInterval = this.config.RefreshIntervalSeconds;
        if (ImGui.SliderFloat("Refresh Interval", ref refreshInterval, 0.1f, 10.0f, "%.1f sec"))
        {
            this.config.RefreshIntervalSeconds = refreshInterval;
            changed = true;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("How often the meter updates displayed DPS and bars. All hits are still recorded in real time.");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextColored(new Vector4(0.70f, 0.76f, 0.86f, 1f), "Slash Commands:");
        ImGui.BulletText("/am or /aethermeter  - Toggle meter visibility");
        ImGui.BulletText("/am config           - Open this settings window");
        ImGui.BulletText("/am test             - Toggle Test Mode");
        ImGui.BulletText("/am lock             - Toggle window position/size lock");
        ImGui.BulletText("/am mode             - Cycle DPS / rDPS / aDPS");
        ImGui.BulletText("/am reset            - Reset encounter");
        ImGui.BulletText("/am cactbot          - Toggle Cactbot overlay");
        ImGui.BulletText("/am cactbot config   - Open Cactbot Config window");

        if (changed)
        {
            this.config.Save();
        }
    }

    private void DrawAppearanceTab()
    {
        var changed = false;

        var currentPalette = ThemePresets.Get(this.config.Theme);
        ImGui.SetNextItemWidth(200f);
        if (ImGui.BeginCombo("Color Theme", currentPalette.DisplayName))
        {
            foreach (var theme in ThemePresets.AllThemes)
            {
                var palette = ThemePresets.Get(theme);
                var selected = theme == this.config.Theme;
                if (ImGui.Selectable(palette.DisplayName, selected))
                {
                    this.config.Theme = theme;
                    changed = true;
                }
            }

            ImGui.EndCombo();
        }

        ImGui.Separator();

        var showHeader = this.config.ShowHeader;
        if (ImGui.Checkbox("Show Encounter Header", ref showHeader))
        {
            this.config.ShowHeader = showHeader;
            changed = true;
        }

        var showIcons = this.config.ShowJobIcons;
        if (ImGui.Checkbox("Show FFXIV Job Icons", ref showIcons))
        {
            this.config.ShowJobIcons = showIcons;
            changed = true;
        }

        var showRanks = this.config.ShowRankNumbers;
        if (ImGui.Checkbox("Show Rank Numbers", ref showRanks))
        {
            this.config.ShowRankNumbers = showRanks;
            changed = true;
        }

        var showPct = this.config.ShowDamagePercent;
        if (ImGui.Checkbox("Show Damage %", ref showPct))
        {
            this.config.ShowDamagePercent = showPct;
            changed = true;
        }

        var showCritDh = this.config.ShowCritDh;
        if (ImGui.Checkbox("Show Crit% / Direct Hit%", ref showCritDh))
        {
            this.config.ShowCritDh = showCritDh;
            changed = true;
        }

        var roundToThousands = this.config.RoundDpsToThousands;
        if (ImGui.Checkbox("Only Update DPS by Thousands (e.g. 31k)", ref roundToThousands))
        {
            this.config.RoundDpsToThousands = roundToThousands;
            changed = true;
        }

        var showJobAnim = this.config.ShowJobAnimations;
        if (ImGui.Checkbox("Show Job Bar Animations", ref showJobAnim))
        {
            this.config.ShowJobAnimations = showJobAnim;
            changed = true;
        }

        var showTopCrown = this.config.ShowTopDpsCrown;
        if (ImGui.Checkbox("Show #1 DPS Pixel Crown", ref showTopCrown))
        {
            this.config.ShowTopDpsCrown = showTopCrown;
            changed = true;
        }

        if (this.config.ShowJobAnimations && this.jobSpriteManager.AvailableJobs.Count > 0)
        {
            var showPartyAnim = this.config.ShowPartyJobAnimations;
            if (ImGui.Checkbox("Show Pixel Sprites for All Party Members", ref showPartyAnim))
            {
                this.config.ShowPartyJobAnimations = showPartyAnim;
                changed = true;
            }

            ImGui.SetNextItemWidth(90f);
            if (ImGui.BeginCombo("Test Job", this.config.TestModePreviewJob))
            {
                foreach (var job in this.jobSpriteManager.AvailableJobs)
                {
                    var selected = string.Equals(job, this.config.TestModePreviewJob, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(job, selected))
                    {
                        this.config.TestModePreviewJob = job;
                        changed = true;
                    }
                }

                ImGui.EndCombo();
            }

            var useCustom = this.config.UseCustomSprites;
            if (ImGui.Checkbox("Allow Custom Sprite Overrides", ref useCustom))
            {
                this.config.UseCustomSprites = useCustom;
                this.jobSpriteManager.UseCustomOverrides = useCustom;
                if (useCustom)
                {
                    this.jobSpriteManager.ReloadCustomSprites(this.config.CustomSpritesPath);
                }

                changed = true;
            }

            if (this.config.UseCustomSprites)
            {
                var displayPath = this.jobSpriteManager.ResolveCustomFolder(this.config.CustomSpritesPath);
                var editedPath = displayPath;
                if (ImGui.InputText("Custom Folder", ref editedPath, 512))
                {
                    this.config.CustomSpritesPath = string.Equals(editedPath.Trim(), this.jobSpriteManager.DefaultCustomFolder, StringComparison.OrdinalIgnoreCase)
                        ? string.Empty
                        : editedPath;
                    changed = true;
                }

                if (ImGui.Button("Open Custom Folder"))
                {
                    try
                    {
                        this.jobSpriteManager.EnsureCustomFolderWithGuide(this.config.CustomSpritesPath);
                        var folderToOpen = this.jobSpriteManager.ResolveCustomFolder(this.config.CustomSpritesPath);
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = folderToOpen,
                            UseShellExecute = true,
                        });
                    }
                    catch
                    {
                        // Ignore shell open failures.
                    }
                }

                ImGui.SameLine();
                if (ImGui.Button("Reload Sprites"))
                {
                    this.jobSpriteManager.ReloadCustomSprites(this.config.CustomSpritesPath);
                }

                ImGui.SameLine();
                ImGui.TextColored(
                    new Vector4(0.70f, 0.76f, 0.86f, 0.90f),
                    $"({this.jobSpriteManager.CustomOverrideCount} custom)");
            }
        }

        ImGui.Separator();

        var maxCombatants = this.config.MaxCombatants;
        if (ImGui.SliderInt("Max Combatants", ref maxCombatants, 1, 24))
        {
            this.config.MaxCombatants = maxCombatants;
            changed = true;
        }

        var barHeight = this.config.BarHeight;
        if (ImGui.SliderFloat("Bar Height", ref barHeight, 18f, 40f, "%.0f px"))
        {
            this.config.BarHeight = barHeight;
            changed = true;
        }

        var barSpacing = this.config.BarSpacing;
        if (ImGui.SliderFloat("Bar Spacing", ref barSpacing, 0f, 10f, "%.0f px"))
        {
            this.config.BarSpacing = barSpacing;
            changed = true;
        }

        var windowOpacity = this.config.WindowOpacity;
        if (ImGui.SliderFloat("Window Opacity", ref windowOpacity, 0.0f, 1.0f, "%.2f"))
        {
            this.config.WindowOpacity = windowOpacity;
            changed = true;
        }

        var barOpacity = this.config.BarOpacity;
        if (ImGui.SliderFloat("Bar Opacity", ref barOpacity, 0.2f, 1.0f, "%.2f"))
        {
            this.config.BarOpacity = barOpacity;
            changed = true;
        }

        if (changed)
        {
            this.config.Save();
        }
    }

    private void DrawDataSourceTab()
    {
        var changed = false;

        ImGui.Text("Combat Data Source:");

        if (ImGui.RadioButton(
            "Native Standalone (Built-in, no extra plugins needed)",
            this.config.DataSource == CombatDataSource.NativeStandalone))
        {
            this.config.DataSource = CombatDataSource.NativeStandalone;
            this.wsClient.Stop();
            changed = true;
        }

        if (ImGui.RadioButton(
            "IINACT / ACT OverlayPlugin WebSocket (DoTs, rDPS, full raid parsing)",
            this.config.DataSource == CombatDataSource.OverlayWebSocket))
        {
            this.config.DataSource = CombatDataSource.OverlayWebSocket;
            if (this.config.AutoConnect)
            {
                this.wsClient.Start(this.config.WebSocketUrl);
            }

            changed = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (this.config.DataSource == CombatDataSource.NativeStandalone)
        {
            DrawNativeSettings(ref changed);
        }
        else
        {
            DrawWebSocketSettings(ref changed);
        }

        if (changed)
        {
            this.config.Save();
        }
    }

    private void DrawNativeSettings(ref bool changed)
    {
        ImGui.Text("Hook Status:");
        ImGui.SameLine();
        if (this.nativeParser.IsHookActive)
        {
            ImGui.TextColored(new Vector4(0.25f, 0.85f, 0.48f, 1f), "Active");
        }
        else
        {
            ImGui.TextColored(new Vector4(0.92f, 0.34f, 0.34f, 1f), $"Error ({this.nativeParser.HookError ?? "Unknown"})");
        }

        var partyOnly = this.config.NativePartyAndSelfOnly;
        if (ImGui.Checkbox("Track Only Self & Party Members", ref partyOnly))
        {
            this.config.NativePartyAndSelfOnly = partyOnly;
            this.nativeParser.PartyAndSelfOnly = partyOnly;
            changed = true;
        }

        var ownDoTsOnly = this.config.NativeOwnDoTsOnly;
        if (ImGui.Checkbox("Only Track My Own DoTs (Exact, No Splitting)", ref ownDoTsOnly))
        {
            this.config.NativeOwnDoTsOnly = ownDoTsOnly;
            this.nativeParser.OwnDoTsOnly = ownDoTsOnly;
            changed = true;
        }

        var resetSec = this.config.NativeResetSeconds;
        if (ImGui.SliderInt("Auto-Reset After Inactivity", ref resetSec, 5, 120, "%d sec"))
        {
            this.config.NativeResetSeconds = resetSec;
            this.nativeParser.InactivityResetSeconds = resetSec;
            changed = true;
        }

        if (ImGui.Button("Reset Encounter Now"))
        {
            this.resetEncounterAction();
        }

        ImGui.Spacing();
        ImGui.TextWrapped(
            "Native mode captures direct hits, crits, direct hits, pet/summon damage, and DoT ticks directly from FFXIV with zero external dependencies. " +
            "Solo DoT ticks are exact; multi-player DoT ticks are split across active debuff appliers (switch to IINACT/ACT mode for FFLogs-style rDPS).");
    }

    private void DrawWebSocketSettings(ref bool changed)
    {
        var statusColor = this.wsClient.State switch
        {
            ConnectionState.Connected => new Vector4(0.25f, 0.85f, 0.48f, 1f),
            ConnectionState.Connecting => new Vector4(0.35f, 0.70f, 0.98f, 1f),
            ConnectionState.Error => new Vector4(0.92f, 0.34f, 0.34f, 1f),
            _ => new Vector4(0.70f, 0.70f, 0.75f, 1f),
        };

        ImGui.Text("Status:");
        ImGui.SameLine();
        ImGui.TextColored(statusColor, this.wsClient.State.ToString());

        if (!string.IsNullOrWhiteSpace(this.wsClient.LastError))
        {
            ImGui.TextColored(new Vector4(0.92f, 0.45f, 0.45f, 1f), $"Last error: {this.wsClient.LastError}");
        }

        var url = this.config.WebSocketUrl;
        if (ImGui.InputText("WebSocket URL", ref url, 256))
        {
            this.config.WebSocketUrl = url;
            changed = true;
        }

        var autoConnect = this.config.AutoConnect;
        if (ImGui.Checkbox("Auto-connect on plugin load", ref autoConnect))
        {
            this.config.AutoConnect = autoConnect;
            changed = true;
        }

        if (ImGui.Button("Connect / Reconnect"))
        {
            this.config.Save();
            this.wsClient.Start(this.config.WebSocketUrl);
        }

        ImGui.SameLine();

        if (ImGui.Button("Disconnect"))
        {
            this.wsClient.Stop();
        }

        ImGui.SameLine();

        if (ImGui.Button("End / Reset Encounter"))
        {
            this.resetEncounterAction();
        }

        ImGui.Spacing();

        var wsAutoReset = this.config.WebSocketAutoReset;
        if (ImGui.Checkbox("Auto-Reset Encounter After Inactivity", ref wsAutoReset))
        {
            this.config.WebSocketAutoReset = wsAutoReset;
            this.wsClient.AutoResetEnabled = wsAutoReset;
            changed = true;
        }

        if (this.config.WebSocketAutoReset)
        {
            var wsResetSec = this.config.WebSocketResetSeconds;
            if (ImGui.SliderInt("Inactivity Timeout", ref wsResetSec, 5, 120, "%d sec"))
            {
                this.config.WebSocketResetSeconds = wsResetSec;
                this.wsClient.AutoResetSeconds = wsResetSec;
                changed = true;
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextWrapped(
            "Requires IINACT (or ACT + OverlayPlugin WSServer) running on ws://127.0.0.1:10501/ws. " +
            "To install IINACT in Dalamud, add this Custom Plugin Repository under /xlsettings -> Experimental:");

        const string iinactRepoUrl = "https://raw.githubusercontent.com/marzent/IINACT/main/repo.json";
        ImGui.TextColored(new Vector4(0.45f, 0.78f, 1.0f, 1f), iinactRepoUrl);

        if (ImGui.Button("Copy IINACT Repo URL"))
        {
            ImGui.SetClipboardText(iinactRepoUrl);
        }

        ImGui.SameLine();
        if (ImGui.Button("Open IINACT GitHub"))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://github.com/marzent/IINACT",
                    UseShellExecute = true,
                });
            }
            catch
            {
                // Ignore browser open failures.
            }
        }
    }

    private void DrawCactbotTab()
    {
        var changed = false;

        var cactbotEnabled = this.config.CactbotEnabled;
        if (ImGui.Checkbox("Enable Cactbot Raidboss Overlay", ref cactbotEnabled))
        {
            this.config.CactbotEnabled = cactbotEnabled;
            this.cactbotManager.SetOverlayEnabled(cactbotEnabled);
            changed = true;
        }

        var cactbotLocked = this.config.CactbotLocked;
        if (ImGui.Checkbox("Lock Cactbot Overlay (Click-Through)", ref cactbotLocked))
        {
            this.config.CactbotLocked = cactbotLocked;
            this.cactbotManager.SetOverlayLocked(cactbotLocked);
            changed = true;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Uncheck to drag/resize the Cactbot overlay window. Check to make it borderless and click-through.");
        }

        ImGui.Spacing();

        if (ImGui.Button("Open Cactbot Config"))
        {
            this.cactbotManager.OpenCactbotConfig();
        }

        ImGui.SameLine();

        if (ImGui.Button("Reload Overlay"))
        {
            this.cactbotManager.ReloadOverlay();
        }

        if (!string.IsNullOrWhiteSpace(this.cactbotManager.LastError))
        {
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(0.95f, 0.40f, 0.40f, 1f), this.cactbotManager.LastError);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var overlayUrl = this.config.CactbotOverlayUrl;
        if (ImGui.InputText("Overlay URL", ref overlayUrl, 512))
        {
            this.config.CactbotOverlayUrl = overlayUrl;
            changed = true;
        }

        var configUrl = this.config.CactbotConfigUrl;
        if (ImGui.InputText("Config URL", ref configUrl, 512))
        {
            this.config.CactbotConfigUrl = configUrl;
            changed = true;
        }

        if (ImGui.Button("Reset URLs to Default"))
        {
            this.config.CactbotOverlayUrl = "https://overlayplugin.github.io/cactbot/ui/raidboss/raidboss.html";
            this.config.CactbotConfigUrl = "https://overlayplugin.github.io/cactbot/ui/config/config.html";
            changed = true;
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextWrapped(
            "Uses Windows Edge WebView2 (lightweight, no bundled Chromium). " +
            "Requires FFXIV in Borderless Windowed mode and IINACT (or ACT OverlayPlugin WSServer) running on your configured WebSocket URL " +
            $"({this.config.WebSocketUrl}) so Cactbot receives live combat events and saves its config.");

        if (changed)
        {
            this.config.Save();
        }
    }
}

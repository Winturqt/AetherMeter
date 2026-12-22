using System;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace AetherMeter;

public enum CombatDataSource
{
    NativeStandalone = 0,
    OverlayWebSocket = 1,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    // Data Source
    public CombatDataSource DataSource { get; set; } = CombatDataSource.NativeStandalone;
    public bool NativePartyAndSelfOnly { get; set; } = true;
    public bool NativeOwnDoTsOnly { get; set; } = true;
    public int NativeResetSeconds { get; set; } = 30;
    public string WebSocketUrl { get; set; } = "ws://127.0.0.1:10501/ws";
    public bool AutoConnect { get; set; } = true;
    public bool WebSocketAutoReset { get; set; } = true;
    public int WebSocketResetSeconds { get; set; } = 30;

    // Visibility & Behavior
    public bool ShowMeter { get; set; } = true;
    public bool TestMode { get; set; } = false;
    public bool HideOutOfCombat { get; set; } = false;
    public bool HideInCutscenes { get; set; } = true;
    public bool LockWindow { get; set; } = false;
    public bool AnonymizeNames { get; set; } = false;
    public bool ShowSelfOnly { get; set; } = false;
    public float RefreshIntervalSeconds { get; set; } = 2.0f;

    // Appearance
    public bool ShowHeader { get; set; } = true;
    public bool ShowJobIcons { get; set; } = true;
    public bool ShowRankNumbers { get; set; } = true;
    public bool ShowDamagePercent { get; set; } = true;
    public bool ShowCritDh { get; set; } = false;
    public bool RoundDpsToThousands { get; set; } = true;
    public bool ShowJobAnimations { get; set; } = true;
    public bool UseCustomSprites { get; set; } = true;
    public string CustomSpritesPath { get; set; } = string.Empty;
    public string TestModePreviewJob { get; set; } = "PLD";

    // Cactbot (WebView2 Overlay)
    public bool CactbotEnabled { get; set; } = false;
    public bool CactbotLocked { get; set; } = false;
    public string CactbotOverlayUrl { get; set; } = "https://overlayplugin.github.io/cactbot/ui/raidboss/raidboss.html";
    public string CactbotConfigUrl { get; set; } = "https://overlayplugin.github.io/cactbot/ui/config/config.html";
    public int CactbotX { get; set; } = 120;
    public int CactbotY { get; set; } = 120;
    public int CactbotWidth { get; set; } = 520;
    public int CactbotHeight { get; set; } = 420;
    public int MaxCombatants { get; set; } = 8;
    public float BarHeight { get; set; } = 24f;
    public float BarSpacing { get; set; } = 3f;
    public float WindowOpacity { get; set; } = 0.72f;
    public float BarOpacity { get; set; } = 0.85f;

    [NonSerialized]
    private IDalamudPluginInterface? pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
    }

    public void Save()
    {
        this.pluginInterface?.SavePluginConfig(this);
    }
}

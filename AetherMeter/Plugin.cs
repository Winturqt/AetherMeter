using System;
using AetherMeter.Services;
using AetherMeter.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AetherMeter;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/aethermeter";
    private const string ShortCommand = "/am";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IFramework framework;
    private readonly IDutyState dutyState;
    private readonly IPluginLog log;
    private readonly Configuration configuration;
    private readonly IDutyState.DutyWipedDelegate onDutyWiped;
    private readonly IDutyState.DutyRecommencedDelegate onDutyRecommenced;
    private bool wipeArchived;
    private DateTimeOffset? pendingWipeClearAt;
    private readonly DeathRecapTracker deathRecapTracker;
    private readonly EncounterHistoryStore historyStore;
    private readonly NativeCombatParser nativeParser;
    private readonly OverlayWebSocketClient wsClient;
    private readonly JobSpriteManager jobSpriteManager;
    private readonly CactbotOverlayManager cactbotManager;
    private readonly WindowSystem windowSystem = new("AetherMeter");
    private readonly MeterWindow meterWindow;
    private readonly ConfigWindow configWindow;
    private readonly DeathRecapWindow deathRecapWindow;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        ICondition condition,
        IClientState clientState,
        IDutyState dutyState,
        IFramework framework,
        ITextureProvider textureProvider,
        IGameInteropProvider gameInteropProvider,
        IObjectTable objectTable,
        IPartyList partyList,
        IDataManager dataManager,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.framework = framework;
        this.dutyState = dutyState;
        this.log = log;

        this.configuration = this.pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (this.configuration.Version < 2)
        {
            this.configuration.Version = 2;
            this.configuration.DataSource = CombatDataSource.NativeStandalone;
            this.configuration.TestMode = false;
            this.configuration.Initialize(this.pluginInterface);
            this.configuration.Save();
        }
        else
        {
            this.configuration.Initialize(this.pluginInterface);
        }

        this.deathRecapTracker = new DeathRecapTracker(framework, objectTable, partyList);
        this.historyStore = new EncounterHistoryStore();
        this.nativeParser = new NativeCombatParser(gameInteropProvider, objectTable, partyList, dataManager, this.deathRecapTracker, log)
        {
            PartyAndSelfOnly = this.configuration.NativePartyAndSelfOnly,
            OwnDoTsOnly = this.configuration.NativeOwnDoTsOnly,
            InactivityResetSeconds = this.configuration.NativeResetSeconds,
        };

        this.wsClient = new OverlayWebSocketClient(log)
        {
            AutoResetEnabled = this.configuration.WebSocketAutoReset,
            AutoResetSeconds = this.configuration.WebSocketResetSeconds,
        };
        if (this.configuration.DataSource == CombatDataSource.OverlayWebSocket && this.configuration.AutoConnect)
        {
            this.wsClient.Start(this.configuration.WebSocketUrl);
        }

        this.jobSpriteManager = new JobSpriteManager(textureProvider, log, this.pluginInterface.ConfigDirectory.FullName)
        {
            UseCustomOverrides = this.configuration.UseCustomSprites,
        };
        if (this.configuration.UseCustomSprites)
        {
            this.jobSpriteManager.ReloadCustomSprites(this.configuration.CustomSpritesPath);
        }

        this.cactbotManager = new CactbotOverlayManager(this.configuration, log, this.pluginInterface.ConfigDirectory.FullName);
        if (this.configuration.CactbotEnabled)
        {
            this.cactbotManager.SetOverlayEnabled(true);
        }

        this.deathRecapWindow = new DeathRecapWindow(this.configuration, this.deathRecapTracker);
        this.configWindow = new ConfigWindow(this.configuration, this.nativeParser, this.wsClient, this.jobSpriteManager, this.cactbotManager, ResetEncounter);
        this.meterWindow = new MeterWindow(
            this.configuration,
            this.nativeParser,
            this.wsClient,
            this.jobSpriteManager,
            this.deathRecapTracker,
            this.historyStore,
            condition,
            clientState,
            dataManager,
            textureProvider,
            () => this.configWindow.IsOpen = true,
            ResetEncounter,
            (name, job, isSelf, histDeaths, pullNum) => this.deathRecapWindow.OpenForPlayer(name, job, isSelf, histDeaths, pullNum));

        this.meterWindow.IsOpen = true;

        this.windowSystem.AddWindow(this.meterWindow);
        this.windowSystem.AddWindow(this.configWindow);
        this.windowSystem.AddWindow(this.deathRecapWindow);

        var commandInfo = new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle AetherMeter. Subcommands: config, test, lock, reset, cactbot, cactbot config",
        };

        this.commandManager.AddHandler(PrimaryCommand, commandInfo);
        this.commandManager.AddHandler(ShortCommand, commandInfo);

        this.pluginInterface.UiBuilder.Draw += this.windowSystem.Draw;
        this.pluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        this.pluginInterface.UiBuilder.OpenMainUi += ToggleMeter;
        this.onDutyWiped = _ => OnDutyWiped();
        this.onDutyRecommenced = _ => OnDutyRecommenced();
        this.dutyState.DutyWiped += this.onDutyWiped;
        this.dutyState.DutyRecommenced += this.onDutyRecommenced;
        this.framework.Update += OnFrameworkUpdate;
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "config":
            case "settings":
            case "cfg":
                ToggleConfigUi();
                break;

            case "test":
                this.configuration.TestMode = !this.configuration.TestMode;
                this.configuration.Save();
                break;

            case "lock":
                this.configuration.LockWindow = !this.configuration.LockWindow;
                this.configuration.Save();
                break;

            case "mode":
                this.configuration.MetricMode = (DpsMetricMode)(((int)this.configuration.MetricMode + 1) % 3);
                this.configuration.Save();
                break;

            case "reset":
                ResetEncounter();
                break;

            case "cactbot":
                this.configuration.CactbotEnabled = !this.configuration.CactbotEnabled;
                this.configuration.Save();
                this.cactbotManager.SetOverlayEnabled(this.configuration.CactbotEnabled);
                break;

            case "cactbot config":
            case "cactbot cfg":
                this.cactbotManager.OpenCactbotConfig();
                break;

            default:
                ToggleMeter();
                break;
        }
    }

    private void OnDutyWiped()
    {
        this.log.Debug("Duty wipe detected; archiving pull and awaiting respawn.");
        this.meterWindow.ArchiveCurrentBeforeReset();
        this.wipeArchived = true;
        // Fallback clear in case DutyRecommenced does not fire (e.g., certain dungeon boss wipes).
        this.pendingWipeClearAt = DateTimeOffset.UtcNow.AddSeconds(4.5);
    }

    private void OnDutyRecommenced()
    {
        this.log.Debug("Duty recommenced; resetting meter to a fresh blank page.");
        this.pendingWipeClearAt = null;
        ResetAfterWipeConfirmed();
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (this.pendingWipeClearAt != null && DateTimeOffset.UtcNow >= this.pendingWipeClearAt.Value)
        {
            this.pendingWipeClearAt = null;
            ResetAfterWipeConfirmed();
        }
    }

    private void ResetAfterWipeConfirmed()
    {
        if (!this.wipeArchived)
        {
            this.meterWindow.ArchiveCurrentBeforeReset();
        }

        this.wipeArchived = false;
        this.nativeParser.ResetEncounter();
        if (this.configuration.DataSource == CombatDataSource.OverlayWebSocket)
        {
            this.wsClient.RequestEndEncounter(awaitFreshEncounter: true);
        }

        this.meterWindow.InvalidateCache();
    }

    private void ResetEncounter()
    {
        this.pendingWipeClearAt = null;
        this.wipeArchived = false;
        this.meterWindow.ArchiveCurrentBeforeReset();
        this.nativeParser.ResetEncounter();
        if (this.configuration.DataSource == CombatDataSource.OverlayWebSocket)
        {
            this.wsClient.RequestEndEncounter(awaitFreshEncounter: true);
        }

        this.meterWindow.InvalidateCache();
    }

    private void ToggleMeter()
    {
        this.configuration.ShowMeter = !this.configuration.ShowMeter;
        this.configuration.Save();
    }

    private void ToggleConfigUi()
    {
        this.configWindow.Toggle();
    }

    public void Dispose()
    {
        this.framework.Update -= OnFrameworkUpdate;
        this.dutyState.DutyWiped -= this.onDutyWiped;
        this.dutyState.DutyRecommenced -= this.onDutyRecommenced;
        this.pluginInterface.UiBuilder.Draw -= this.windowSystem.Draw;
        this.pluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        this.pluginInterface.UiBuilder.OpenMainUi -= ToggleMeter;

        this.commandManager.RemoveHandler(PrimaryCommand);
        this.commandManager.RemoveHandler(ShortCommand);

        this.windowSystem.RemoveAllWindows();
        this.cactbotManager.Dispose();
        this.nativeParser.Dispose();
        this.deathRecapTracker.Dispose();
        this.wsClient.Dispose();
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;
using AetherMeter.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherMeter.Windows;

public sealed class DeathRecapWindow : Window
{
    private readonly Configuration config;
    private readonly DeathRecapTracker deathRecapTracker;

    private string targetPlayerName = string.Empty;
    private string targetPlayerJob = string.Empty;
    private bool targetIsSelf;
    private IReadOnlyList<DeathRecord>? historicalDeathsOverride;

    public DeathRecapWindow(Configuration config, DeathRecapTracker deathRecapTracker)
        : base("Death Recap###AetherMeterDeathRecap")
    {
        this.config = config;
        this.deathRecapTracker = deathRecapTracker;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 260),
            MaximumSize = new Vector2(960, 720),
        };

        this.Size = new Vector2(600, 340);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void OpenForPlayer(string playerName, string job, bool isSelf, IReadOnlyList<DeathRecord>? historicalDeaths = null, int? pullNumber = null)
    {
        this.targetPlayerName = playerName;
        this.targetPlayerJob = job;
        this.targetIsSelf = isSelf;
        this.historicalDeathsOverride = historicalDeaths;
        var pullSuffix = pullNumber != null ? $" [Pull #{pullNumber}]" : string.Empty;
        this.WindowName = string.IsNullOrWhiteSpace(job)
            ? $"Death Recap — {playerName}{pullSuffix}###AetherMeterDeathRecap"
            : $"Death Recap — {playerName} ({job}){pullSuffix}###AetherMeterDeathRecap";
        this.IsOpen = true;
    }

    public override void Draw()
    {
        if (string.IsNullOrWhiteSpace(this.targetPlayerName))
        {
            ImGui.TextColored(new Vector4(0.70f, 0.75f, 0.85f, 0.90f), "Click a player's death badge on the meter to view their recap.");
            return;
        }

        var deaths = this.historicalDeathsOverride
            ?? this.deathRecapTracker.GetDeathsForPlayer(
                this.targetPlayerName,
                this.targetIsSelf,
                this.config.TestMode);

        if (deaths.Count == 0)
        {
            ImGui.TextColored(
                new Vector4(0.75f, 0.78f, 0.85f, 0.90f),
                $"No recorded death log for {this.targetPlayerName} in this encounter.");
            return;
        }

        if (deaths.Count == 1)
        {
            DrawDeathDetails(deaths[0]);
            return;
        }

        if (ImGui.BeginTabBar("AetherMeterDeathTabs"))
        {
            for (var i = 0; i < deaths.Count; i++)
            {
                var d = deaths[i];
                var timeLabel = d.DiedAt.ToLocalTime().ToString("HH:mm:ss");
                if (ImGui.BeginTabItem($"Death #{d.DeathNumber} ({timeLabel})###DeathTab{i}"))
                {
                    DrawDeathDetails(d);
                    ImGui.EndTabItem();
                }
            }

            ImGui.EndTabBar();
        }
    }

    private static void DrawDeathDetails(DeathRecord death)
    {
        long totalDamage = 0;
        long totalHealing = 0;
        for (var i = 0; i < death.Events.Count; i++)
        {
            if (death.Events[i].IsHeal)
            {
                totalHealing += death.Events[i].Amount;
            }
            else
            {
                totalDamage += death.Events[i].Amount;
            }
        }

        var diedTime = death.DiedAt.ToLocalTime().ToString("HH:mm:ss");
        ImGui.TextColored(new Vector4(0.95f, 0.45f, 0.45f, 1f), $"Died at {diedTime}");
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.72f, 0.76f, 0.84f, 0.90f), $"  |  Last 10s Damage Taken: -{totalDamage:N0}");
        if (totalHealing > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.42f, 0.88f, 0.58f, 0.95f), $"  |  Healing: +{totalHealing:N0}");
        }

        ImGui.Spacing();

        if (death.Events.Count == 0)
        {
            ImGui.TextColored(new Vector4(0.72f, 0.76f, 0.84f, 0.85f), "No incoming damage/healing events captured in the 10 seconds before death.");
            return;
        }

        var flags = ImGuiTableFlags.BordersInnerH
            | ImGuiTableFlags.RowBg
            | ImGuiTableFlags.Resizable
            | ImGuiTableFlags.ScrollY;

        if (ImGui.BeginTable("DeathEventsTable", 5, flags))
        {
            ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 62f);
            ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthStretch, 0.9f);
            ImGui.TableSetupColumn("Ability", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("Amount", ImGuiTableColumnFlags.WidthFixed, 118f);
            ImGui.TableSetupColumn("HP", ImGuiTableColumnFlags.WidthFixed, 110f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < death.Events.Count; i++)
            {
                var ev = death.Events[i];
                var relSec = Math.Max(0d, (death.DiedAt - ev.Timestamp).TotalSeconds);

                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextColored(new Vector4(0.72f, 0.76f, 0.84f, 0.90f), $"-{relSec:0.0}s");

                ImGui.TableNextColumn();
                ImGui.Text(ev.SourceName);

                ImGui.TableNextColumn();
                ImGui.Text(ev.ActionName);

                ImGui.TableNextColumn();
                var tag = (ev.IsCrit, ev.IsDirectHit) switch
                {
                    (true, true) => " (CDH)",
                    (true, false) => " (Crit)",
                    (false, true) => " (DH)",
                    _ => string.Empty,
                };

                if (ev.IsHeal)
                {
                    ImGui.TextColored(new Vector4(0.38f, 0.88f, 0.56f, 1f), $"+{ev.Amount:N0}{tag}");
                }
                else
                {
                    ImGui.TextColored(new Vector4(0.96f, 0.42f, 0.42f, 1f), $"-{ev.Amount:N0}{tag}");
                }

                ImGui.TableNextColumn();
                if (ev.TargetHpAfter == 0 && !ev.IsHeal)
                {
                    ImGui.TextColored(new Vector4(1f, 0.30f, 0.30f, 1f), "0 (Fatal)");
                }
                else if (ev.TargetMaxHp > 0)
                {
                    ImGui.TextColored(new Vector4(0.80f, 0.84f, 0.90f, 0.90f), $"{ev.TargetHpAfter:N0}/{ev.TargetMaxHp:N0}");
                }
                else
                {
                    ImGui.Text("-");
                }
            }

            ImGui.EndTable();
        }
    }
}

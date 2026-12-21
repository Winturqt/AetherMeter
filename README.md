# AetherMeter

A clean, modern minimal DPS meter plugin for Final Fantasy XIV (Dalamud API 15), backed by **IINACT** or **ACT + OverlayPlugin WebSocket**.

## Features
- **IINACT / OverlayPlugin WebSocket client** (`ws://127.0.0.1:10501/ws`) with automatic reconnection and `CombatData` subscription.
- **Clean translucent ImGui overlay** with job-colored bars, native FFXIV job icons, rank numbers, damage %, optional Crit/DH%, and hover tooltips.
- **Built-in Test Mode** with a sample 8-player raid encounter so you can customize layout and styling outside of combat.
- **Click-through lock**, hide out of combat, hide in cutscenes, and name anonymization.

## Prerequisites
1. **.NET 10 SDK** (required for `Dalamud.NET.Sdk/15.0.0`):
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
2. **XIVLauncher + Dalamud** installed (and **IINACT** or **ACT OverlayPlugin WSServer** running for live combat data).

## Build
```powershell
dotnet build
```

## Load in FFXIV (Dalamud)
1. Launch FFXIV through XIVLauncher.
2. Run `/xlsettings` in-game → open the **Experimental** tab.
3. Under **Dev Plugin Locations**, add the build output folder:
   `AetherMeter\bin\Debug\` (or `bin\Release\`).
4. Open `/xlplugins` → **Dev Tools** and enable **AetherMeter**.

## Slash Commands
- `/am` or `/aethermeter` — Toggle meter visibility
- `/am config` — Open settings window
- `/am test` — Toggle Test Mode (sample 8-player party)
- `/am lock` — Toggle click-through lock

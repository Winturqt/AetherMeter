using System.Numerics;

namespace AetherMeter.Data;

public enum MeterTheme
{
    AetherSlate = 0,
    FfxivClassicGold = 1,
    CrystalIce = 2,
    ShadowbringersViolet = 3,
    UltraMinimal = 4,
}

public readonly record struct ThemePalette(
    string DisplayName,
    Vector3 WindowBgRgb,
    Vector4 BorderColor,
    float BorderSize,
    Vector4 HeaderText,
    Vector4 SubtleText,
    Vector4 Separator,
    Vector4 BarTrack,
    Vector4 SelfBorder,
    Vector4 ButtonBg);

public static class ThemePresets
{
    public static readonly MeterTheme[] AllThemes =
    [
        MeterTheme.AetherSlate,
        MeterTheme.FfxivClassicGold,
        MeterTheme.CrystalIce,
        MeterTheme.ShadowbringersViolet,
        MeterTheme.UltraMinimal,
    ];

    public static ThemePalette Get(MeterTheme theme)
    {
        return theme switch
        {
            MeterTheme.FfxivClassicGold => new ThemePalette(
                DisplayName: "FFXIV Classic Gold",
                WindowBgRgb: new Vector3(0.09f, 0.08f, 0.07f),
                BorderColor: new Vector4(0.76f, 0.62f, 0.34f, 0.70f),
                BorderSize: 1.2f,
                HeaderText: new Vector4(0.98f, 0.92f, 0.76f, 0.98f),
                SubtleText: new Vector4(0.82f, 0.75f, 0.58f, 0.90f),
                Separator: new Vector4(0.76f, 0.62f, 0.34f, 0.35f),
                BarTrack: new Vector4(1f, 0.94f, 0.80f, 0.07f),
                SelfBorder: new Vector4(0.95f, 0.80f, 0.42f, 0.75f),
                ButtonBg: new Vector4(0.76f, 0.62f, 0.34f, 0.14f)),

            MeterTheme.CrystalIce => new ThemePalette(
                DisplayName: "Crystal Ice",
                WindowBgRgb: new Vector3(0.05f, 0.09f, 0.14f),
                BorderColor: new Vector4(0.45f, 0.82f, 0.98f, 0.50f),
                BorderSize: 1.0f,
                HeaderText: new Vector4(0.90f, 0.97f, 1.00f, 0.98f),
                SubtleText: new Vector4(0.65f, 0.85f, 0.95f, 0.90f),
                Separator: new Vector4(0.45f, 0.82f, 0.98f, 0.25f),
                BarTrack: new Vector4(0.75f, 0.93f, 1.00f, 0.07f),
                SelfBorder: new Vector4(0.55f, 0.90f, 1.00f, 0.70f),
                ButtonBg: new Vector4(0.45f, 0.82f, 0.98f, 0.12f)),

            MeterTheme.ShadowbringersViolet => new ThemePalette(
                DisplayName: "Shadowbringers Violet",
                WindowBgRgb: new Vector3(0.08f, 0.05f, 0.12f),
                BorderColor: new Vector4(0.62f, 0.38f, 0.92f, 0.55f),
                BorderSize: 1.0f,
                HeaderText: new Vector4(0.95f, 0.90f, 1.00f, 0.98f),
                SubtleText: new Vector4(0.78f, 0.66f, 0.92f, 0.90f),
                Separator: new Vector4(0.62f, 0.38f, 0.92f, 0.30f),
                BarTrack: new Vector4(0.85f, 0.72f, 1.00f, 0.07f),
                SelfBorder: new Vector4(0.78f, 0.55f, 1.00f, 0.70f),
                ButtonBg: new Vector4(0.62f, 0.38f, 0.92f, 0.14f)),

            MeterTheme.UltraMinimal => new ThemePalette(
                DisplayName: "Ultra-Minimal",
                WindowBgRgb: new Vector3(0.03f, 0.03f, 0.04f),
                BorderColor: Vector4.Zero,
                BorderSize: 0f,
                HeaderText: new Vector4(0.94f, 0.94f, 0.96f, 0.92f),
                SubtleText: new Vector4(0.68f, 0.68f, 0.72f, 0.85f),
                Separator: new Vector4(1f, 1f, 1f, 0.06f),
                BarTrack: new Vector4(1f, 1f, 1f, 0.03f),
                SelfBorder: new Vector4(1f, 1f, 1f, 0.30f),
                ButtonBg: new Vector4(1f, 1f, 1f, 0.04f)),

            _ => new ThemePalette(
                DisplayName: "Aether Slate",
                WindowBgRgb: new Vector3(0.07f, 0.08f, 0.11f),
                BorderColor: Vector4.Zero,
                BorderSize: 0f,
                HeaderText: new Vector4(0.92f, 0.94f, 0.98f, 0.95f),
                SubtleText: new Vector4(0.70f, 0.75f, 0.85f, 0.90f),
                Separator: new Vector4(1f, 1f, 1f, 0.10f),
                BarTrack: new Vector4(1f, 1f, 1f, 0.06f),
                SelfBorder: new Vector4(1f, 1f, 1f, 0.45f),
                ButtonBg: new Vector4(1f, 1f, 1f, 0.06f)),
        };
    }
}

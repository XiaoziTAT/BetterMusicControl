using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class OverlayPalette(Configuration config)
{
    internal static readonly Vector4 LightInk = new(0.105f, 0.122f, 0.150f, 1f);
    internal static readonly Vector4 LightMuted = new(0.42f, 0.46f, 0.52f, 1f);
    internal static readonly Vector4 DarkInk = new(0.95f, 0.965f, 0.985f, 1f);
    internal static readonly Vector4 DarkMuted = new(0.62f, 0.67f, 0.74f, 1f);
    internal static readonly Vector4 ModernAccent = new(0.07f, 0.76f, 0.43f, 1f);
    internal bool IsMiniMode => config.IdleMode == OverlayIdleMode.MiniVinyl;
    internal bool IsGeminiAnime => config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
    internal bool IsDeepSeekWhale => config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
    internal bool IsClaude => config.ThemeStyle == OverlayThemeStyle.ClaudeOjousama;
    internal bool IsGpt => config.ThemeStyle == OverlayThemeStyle.GptDragon;
    internal bool IsJokebear => config.ThemeStyle == OverlayThemeStyle.Jokebear;

    internal bool IsCustomTheme => config.ThemeStyle is OverlayThemeStyle.Custom
        or OverlayThemeStyle.TransparentLyric
        or OverlayThemeStyle.NetEaseRed;
    internal bool IsDark => config.ThemeStyle == OverlayThemeStyle.Dark
        || IsDeepSeekWhale
        || IsGpt
        || (IsCustomTheme && IsDarkSurface(config.CustomBackgroundColor));
    internal static readonly Vector4 NetEaseRedDefaultAccent = new(0.92f, 0.23f, 0.25f, 1f);

    internal Vector4 AccentColor => config.ThemeStyle switch
    {
        OverlayThemeStyle.Jokebear => config.UseCustomAccentInPreset ? config.CustomAccentColor : JokebearSkinAssets.BlushCoral,
        OverlayThemeStyle.GptDragon => config.UseCustomAccentInPreset ? config.CustomAccentColor : GptSkinAssets.PlatinumSilver,
        OverlayThemeStyle.ClaudeOjousama => config.UseCustomAccentInPreset ? config.CustomAccentColor : ClaudeSkinAssets.Coral,
        OverlayThemeStyle.GeminiAnime => config.UseCustomAccentInPreset ? config.CustomAccentColor : GeminiSkinAssets.RoyalViolet,
        OverlayThemeStyle.DeepSeekWhale => config.UseCustomAccentInPreset ? config.CustomAccentColor : DeepSeekSkinAssets.GlacierAqua,
        OverlayThemeStyle.NetEaseRed => config.UseCustomAccentInPreset ? config.CustomAccentColor : NetEaseRedDefaultAccent,
        OverlayThemeStyle.TransparentLyric => config.UseCustomAccentInPreset ? config.CustomAccentColor : ModernAccent,
        OverlayThemeStyle.Custom => config.CustomAccentColor,
        _ => config.UseCustomAccentInPreset ? config.CustomAccentColor : ModernAccent,
    };
    internal Vector4 InkColor => IsJokebear ? JokebearSkinAssets.InkBlack : IsGpt ? GptSkinAssets.MirrorSilver : IsClaude ? ClaudeSkinAssets.Cocoa : IsGeminiAnime
        ? GeminiSkinAssets.DeepIndigo
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.FoamWhite
            : (IsCustomTheme
                ? config.CustomPrimaryTextColor
                : (IsDark ? DarkInk : LightInk)));
    internal Vector4 MutedColor => IsJokebear ? JokebearSkinAssets.PencilGray : IsGpt ? GptSkinAssets.SilverMist : IsClaude ? ClaudeSkinAssets.Mocha : IsGeminiAnime
        ? GeminiSkinAssets.DustyViolet
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.IceMist
            : (IsCustomTheme
                ? config.CustomSecondaryTextColor
                : (IsDark ? DarkMuted : LightMuted)));

    internal static bool IsDarkSurface(Vector4 color) =>
        (color.X * 0.2126f + color.Y * 0.7152f + color.Z * 0.0722f) < 0.52f;
}

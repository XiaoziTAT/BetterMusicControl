using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Configuration;

namespace BetterMusicControl;

public enum OverlayThemeStyle
{
    Light = 0,
    Dark = 1,
    Custom = 2,
    GeminiAnime = 3,
    DeepSeekWhale = 4,
    TransparentLyric = 5,
    NetEaseRed = 6,
    ClaudeOjousama = 7,
    GptDragon = 8,
    Jokebear = 9,
}

public enum OverlayLyricMode
{
    Scrolling = 0,
    DoubleLine = 1,
}

public enum SizingMode { Adaptive, TextOnly, Manual }
public enum EdgeMode { Balanced, Soft, Crisp, Manual }
public enum ScrollMode { Balanced, Relaxed, Compact, Manual }

internal readonly record struct DisplaySettings(float UiScale, float PrimaryFontSize, float SecondaryFontSize,
    float PlaylistFontSize, float FontWeight);

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 11;
    public int Version { get; set; } = CurrentVersion;

    public SizingMode Sizing { get; set; } = SizingMode.Adaptive;
    public EdgeMode Edges { get; set; } = EdgeMode.Balanced;
    public ScrollMode Scroll { get; set; } = ScrollMode.Balanced;
    public float ReadingScale { get; set; } = 1;
    public float TextOnlyScale { get; set; } = 1;

    // Keep manual settings intact. Only the UI thread owns the resolved values.
    [NonSerialized] internal DisplaySettings? Automatic;
    internal DisplaySettings Display => Sizing != SizingMode.Manual && Automatic is { } a
        ? a : new(UiScale, PrimaryFontSize, SecondaryFontSize, PlaylistFontSize, FontWeight);

    internal void SetSizing(SizingMode mode)
    {
        if (mode == SizingMode.TextOnly && Sizing != mode) TextOnlyScale = Display.UiScale;
        Sizing = mode;
        Automatic = null;
        AutoLayoutSizing = mode != SizingMode.Manual;
    }

    public string PreferredPlayer { get; set; } = PlayerOptions.Auto;
    public bool QuickLaunchEnabled { get; set; } = true;
    public string QuickLaunchPlayer { get; set; } = PlayerLauncher.AutoKey;
    public bool AutoLaunchPlayerOnStartup { get; set; }
    public string QuickLaunchCustomPath { get; set; } = string.Empty;
    public string QuickLaunchCustomArgs { get; set; } = string.Empty;
    public Dictionary<string, string> QuickLaunchPlayerPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool OverlayEnabled { get; set; } = true;
    public bool OverlayLocked { get; set; }
    public OverlayThemeStyle ThemeStyle { get; set; } = OverlayThemeStyle.Light;

    // Appearance personalization
    public float BackgroundOpacity { get; set; } = 0.88f;
    public bool ShowCoverBackdrop { get; set; } = true;
    public float CoverBackdropOpacity { get; set; } = 0.48f;
    public float CornerRadius { get; set; } = 22f;
    public float BorderOpacity { get; set; } = 1.0f;
    public bool UseCustomAccentInPreset { get; set; }
    public Vector4 CustomBackgroundColor { get; set; } = OverlayColorPresets.DarkBackground;
    public Vector4 CustomPrimaryTextColor { get; set; } = OverlayColorPresets.DarkInk;
    public Vector4 CustomSecondaryTextColor { get; set; } = OverlayColorPresets.DarkMuted;
    public Vector4 CustomAccentColor { get; set; } = OverlayColorPresets.DefaultAccent;

    // Font & HD rendering personalization
    public OverlayFontSource FontSource { get; set; } = OverlayFontSource.NotoSansCjkMedium;
    public string SystemFontFile { get; set; } = "msyh.ttc";
    public string CustomFontPath { get; set; } = string.Empty;
    public float PrimaryFontSize { get; set; } = 21f;
    public float SecondaryFontSize { get; set; } = 14f;
    public float PlaylistFontSize { get; set; } = 15f;
    public float FontWeight { get; set; } = 0.66f;
    public float UiScale { get; set; } = 1.0f;
    public bool AutoLayoutSizing { get; set; }
    public bool TextShadow { get; set; }
    public float TextShadowOpacity { get; set; } = 0.55f;
    public bool UseVectorTextRenderer { get; set; } = true;
    public bool UseVectorIconRenderer { get; set; } = true;
    public bool VectorRenderAutoTune { get; set; } = true;
    public float VectorTextSharpness { get; set; } = 1.15f;
    public float TextOutlineThickness { get; set; } = 0.0f;
    public bool TextOutlineAutoColor { get; set; } = true;
    public Vector4 TextOutlineColor { get; set; } = new(0.04f, 0.05f, 0.08f, 0.92f);

    public int WindowWidth { get; set; } = 460;
    public int WindowHeight { get; set; } = 128;
    public int RefreshIntervalMs { get; set; } = 500;

    // Idle mode & Mini vinyl mode
    public OverlayIdleMode IdleMode { get; set; } = OverlayIdleMode.Lyrics;
    public OverlayLyricMode LyricMode { get; set; } = OverlayLyricMode.Scrolling;
    public MiniExpandDirection MiniExpandDirection { get; set; } = MiniExpandDirection.Auto;
    public int MiniHoverDelayMs { get; set; } = 120;
    public int MiniVinylSize { get; set; } = 70;

    // Detached playlist window
    public bool PlaylistAttachToOverlay { get; set; } = true;
    public bool PlaylistCloseOnOutsideClick { get; set; }
    public bool PlaylistSidebarOpen { get; set; } = true;
    public int PlaylistSidebarWidth { get; set; } = 192;
    public int PlaylistWindowWidth { get; set; } = 360;
    public int PlaylistWindowHeight { get; set; } = 360;

    public bool AutoAdaptiveLyricSpeed { get; set; } = true;
    public float MarqueeSpeed { get; set; } = 32f;
    public float MarqueeGap { get; set; } = 42f;

    // FF14-native automatic visibility conditions
    public bool HideInCutscene { get; set; } = true;
    public bool HideInGpose { get; set; } = true;
    public bool HideWhenGameUiHidden { get; set; } = true;
    public bool HideInCombat { get; set; }

    public void Normalize()
    {
        if (Version < 2)
        {
            // Seamless migration from v1 configs without overwriting user's Light/Dark choice.
            Version = 2;
            BackgroundOpacity = 0.88f;
            ShowCoverBackdrop = true;
            CoverBackdropOpacity = 0.48f;
            CornerRadius = 22f;
            BorderOpacity = 1.0f;
            FontSource = OverlayFontSource.NotoSansCjkMedium;
            SystemFontFile = "msyh.ttc";
            PrimaryFontSize = 21f;
            SecondaryFontSize = 14f;
            UiScale = 1.0f;
            TextShadowOpacity = 0.55f;
        }

        if (Version < 4)
        {
            Version = 4;
            UseVectorTextRenderer = true;
            UseVectorIconRenderer = true;
            VectorRenderAutoTune = true;
            VectorTextSharpness = 1.15f;
            TextOutlineAutoColor = true;
            TextOutlineColor = new Vector4(0.04f, 0.05f, 0.08f, 0.92f);
            if (ThemeStyle == OverlayThemeStyle.TransparentLyric && TextOutlineThickness <= 0.01f)
            {
                TextOutlineThickness = 1.50f;
            }
        }

        if (Version < 5)
        {
            Version = 5;
            if (PlaylistFontSize <= 0f)
            {
                PlaylistFontSize = 15f;
            }
        }

        if (Version < 6)
        {
            Version = 6;
            AutoAdaptiveLyricSpeed = true;
        }

        if (Version < 7)
        {
            Version = 7;
            // Source Han/Noto Medium is visually lighter in the isolated atlas than
            // common Windows UI fonts, so migrate old profiles to a restrained weight.
            FontWeight = 0.66f;
        }

        if (Version < 8)
        {
            Version = 8;
            LyricMode = OverlayLyricMode.Scrolling;
        }

        if (Version < 9)
        {
            Version = 9;
            // QQ Music / KuGou user playlists are now available alongside the
            // NetEase sidebar; surface it once for existing profiles.
            PlaylistSidebarOpen = true;
        }

        if (Version < 10)
        {
            Version = 10;
            QuickLaunchEnabled = true;
            QuickLaunchPlayer = PlayerLauncher.AutoKey;
            AutoLaunchPlayerOnStartup = false;
        }

        if (Version < 11)
        {
            Sizing = AutoLayoutSizing ? SizingMode.Adaptive : SizingMode.Manual;
            TextOnlyScale = UiScale;
            Edges = VectorRenderAutoTune ? EdgeMode.Balanced : EdgeMode.Manual;
            Scroll = AutoAdaptiveLyricSpeed ? ScrollMode.Balanced : ScrollMode.Manual;
            Version = 11;
        }

        if (!Enum.IsDefined(Sizing)) Sizing = SizingMode.Manual;
        if (!Enum.IsDefined(Edges)) Edges = EdgeMode.Balanced;
        if (!Enum.IsDefined(Scroll)) Scroll = ScrollMode.Balanced;
        ReadingScale = ClampFinite(ReadingScale, .85f, 1.20f, 1f);
        TextOnlyScale = ClampFinite(TextOnlyScale, .75f, 1.60f, 1f);
        // Preserve legacy switches for reading a v10 profile and downgrading to RC1.
        AutoLayoutSizing = Sizing != SizingMode.Manual;
        VectorRenderAutoTune = Edges != EdgeMode.Manual;
        AutoAdaptiveLyricSpeed = Scroll != ScrollMode.Manual;

        PreferredPlayer = PlayerOptions.Normalize(PreferredPlayer);
        QuickLaunchPlayer = PlayerLauncher.NormalizeTargetKey(QuickLaunchPlayer);
        QuickLaunchCustomPath = PlayerLauncher.NormalizeExecutablePath(QuickLaunchCustomPath);
        QuickLaunchCustomArgs = QuickLaunchCustomArgs?.Trim() ?? string.Empty;
        if (QuickLaunchPlayerPaths is null)
        {
            QuickLaunchPlayerPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            var normalizedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in QuickLaunchPlayerPaths)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                {
                    var normalizedValue = PlayerLauncher.NormalizeExecutablePath(pair.Value);
                    if (!string.IsNullOrWhiteSpace(normalizedValue))
                    {
                        normalizedPaths[pair.Key.Trim()] = normalizedValue;
                    }
                }
            }

            QuickLaunchPlayerPaths = normalizedPaths;
        }
        if (!Enum.IsDefined(ThemeStyle))
        {
            ThemeStyle = OverlayThemeStyle.Light;
        }

        if (!Enum.IsDefined(FontSource))
        {
            FontSource = OverlayFontSource.NotoSansCjkMedium;
        }

        if (!Enum.IsDefined(IdleMode))
        {
            IdleMode = OverlayIdleMode.Lyrics;
        }

        if (!Enum.IsDefined(LyricMode))
        {
            LyricMode = OverlayLyricMode.Scrolling;
        }

        if (!Enum.IsDefined(MiniExpandDirection))
        {
            MiniExpandDirection = MiniExpandDirection.Auto;
        }

        MiniHoverDelayMs = Math.Clamp(MiniHoverDelayMs, 0, 400);
        MiniVinylSize = MiniVinylSize <= 0 ? 70 : Math.Clamp(MiniVinylSize, 48, 240);
        PlaylistSidebarWidth = PlaylistSidebarWidth <= 0 ? 192 : Math.Clamp(PlaylistSidebarWidth, 130, 360);
        PlaylistWindowWidth = PlaylistWindowWidth <= 0 ? 360 : Math.Clamp(PlaylistWindowWidth, 220, 720);
        PlaylistWindowHeight = PlaylistWindowHeight <= 0 ? 360 : Math.Clamp(PlaylistWindowHeight, 200, 760);

        BackgroundOpacity = ClampFinite(BackgroundOpacity, 0f, 1f, 0.88f);
        CoverBackdropOpacity = ClampFinite(CoverBackdropOpacity, 0f, 1f, 0.48f);
        CornerRadius = ClampFinite(CornerRadius, 0f, 32f, 22f);
        BorderOpacity = ClampFinite(BorderOpacity, 0f, 1f, 1.0f);

        CustomBackgroundColor = ClampColor(CustomBackgroundColor, OverlayColorPresets.DarkBackground);
        CustomPrimaryTextColor = ClampColor(CustomPrimaryTextColor, OverlayColorPresets.DarkInk);
        CustomSecondaryTextColor = ClampColor(CustomSecondaryTextColor, OverlayColorPresets.DarkMuted);
        CustomAccentColor = ClampColor(CustomAccentColor, OverlayColorPresets.DefaultAccent);

        SystemFontFile = string.IsNullOrWhiteSpace(SystemFontFile)
            ? "msyh.ttc"
            : SystemFontFile.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(SystemFontFile))
        {
            SystemFontFile = "msyh.ttc";
        }

        CustomFontPath = CustomFontPath?.Trim().Trim('"', '\'').Trim() ?? string.Empty;
        PrimaryFontSize = ClampFinite(PrimaryFontSize, 13f, 36f, 21f);
        SecondaryFontSize = ClampFinite(SecondaryFontSize, 10f, 24f, 14f);
        PlaylistFontSize = ClampFinite(PlaylistFontSize, 11f, 26f, 15f);
        FontWeight = ClampFinite(FontWeight, 0f, 1f, 0.66f);
        UiScale = ClampFinite(UiScale, 0.75f, 1.60f, 1.0f);
        TextShadowOpacity = ClampFinite(TextShadowOpacity, 0.1f, 1.0f, 0.55f);
        VectorTextSharpness = ClampFinite(VectorTextSharpness, 0.85f, 1.50f, 1.15f);
        TextOutlineThickness = ClampFinite(TextOutlineThickness, 0.0f, 3.0f, 0.0f);
        TextOutlineColor = new Vector4(
            ClampFinite(TextOutlineColor.X, 0f, 1f, 0.04f),
            ClampFinite(TextOutlineColor.Y, 0f, 1f, 0.05f),
            ClampFinite(TextOutlineColor.Z, 0f, 1f, 0.08f),
            ClampFinite(TextOutlineColor.W, 0.1f, 1f, 0.92f));

        WindowWidth = WindowWidth <= 0 ? 460 : Math.Clamp(WindowWidth, 400, 900);
        WindowHeight = WindowHeight <= 0 ? 128 : Math.Clamp(WindowHeight, 110, 220);
        RefreshIntervalMs = Math.Clamp(RefreshIntervalMs, 250, 10_000);
        MarqueeSpeed = ClampFinite(MarqueeSpeed, 10f, 100f, 32f);
        MarqueeGap = ClampFinite(MarqueeGap, 12f, 100f, 42f);
    }

    // Manual outlines belong to the font settings. Theme changes affect automatic contrast only.
    public void ApplyLightPreset()
    {
        ThemeStyle = OverlayThemeStyle.Light;
        BackgroundOpacity = 0.88f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.56f;
        CornerRadius = 22f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = OverlayColorPresets.DefaultAccent;
        TextShadow = false;
    }

    public void ApplyDarkPreset()
    {
        ThemeStyle = OverlayThemeStyle.Dark;
        BackgroundOpacity = 0.85f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.42f;
        CornerRadius = 22f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = OverlayColorPresets.DefaultAccent;
        TextShadow = false;
    }

    public void ApplyTransparentLyricPreset()
    {
        ThemeStyle = OverlayThemeStyle.TransparentLyric;
        BackgroundOpacity = 0.12f;
        ShowCoverBackdrop = false;
        CoverBackdropOpacity = 0f;
        CornerRadius = 20f;
        BorderOpacity = 0.18f;
        UseCustomAccentInPreset = false;
        CustomBackgroundColor = new Vector4(0.05f, 0.06f, 0.09f, 1f);
        CustomPrimaryTextColor = new Vector4(1f, 1f, 1f, 1f);
        CustomSecondaryTextColor = new Vector4(0.84f, 0.88f, 0.94f, 1f);
        CustomAccentColor = OverlayColorPresets.DefaultAccent;
        TextShadow = true;
        TextShadowOpacity = 0.68f;
    }

    public void ApplyNetEaseRedPreset()
    {
        ThemeStyle = OverlayThemeStyle.NetEaseRed;
        BackgroundOpacity = 0.88f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.36f;
        CornerRadius = 22f;
        BorderOpacity = 0.90f;
        UseCustomAccentInPreset = false;
        CustomBackgroundColor = new Vector4(0.11f, 0.08f, 0.09f, 1f);
        CustomPrimaryTextColor = new Vector4(0.98f, 0.96f, 0.96f, 1f);
        CustomSecondaryTextColor = new Vector4(0.75f, 0.68f, 0.70f, 1f);
        CustomAccentColor = new Vector4(0.92f, 0.23f, 0.25f, 1f);
        TextShadow = false;
    }

    public void ApplyGeminiAnimePreset()
    {
        ThemeStyle = OverlayThemeStyle.GeminiAnime;
        BackgroundOpacity = 0.93f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.16f;
        CornerRadius = 22f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = new Vector4(0.467f, 0.388f, 0.855f, 1f);
        TextShadow = false;
    }

    public void ApplyDeepSeekWhalePreset()
    {
        ThemeStyle = OverlayThemeStyle.DeepSeekWhale;
        BackgroundOpacity = 0.86f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.18f;
        CornerRadius = 22f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = new Vector4(0.282f, 0.839f, 1.000f, 1f);
        TextShadow = false;
    }

    public void ApplyClaudeOjousamaPreset()
    {
        ThemeStyle = OverlayThemeStyle.ClaudeOjousama;
        BackgroundOpacity = 0.94f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.12f;
        CornerRadius = 20f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = new Vector4(0.910f, 0.502f, 0.227f, 1f);
        TextShadow = false;
    }

    public void ApplyGptDragonPreset()
    {
        ThemeStyle = OverlayThemeStyle.GptDragon;
        BackgroundOpacity = 0.88f;
        ShowCoverBackdrop = true;
        CoverBackdropOpacity = 0.14f;
        CornerRadius = 18f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = new Vector4(0.847f, 0.906f, 0.988f, 1f);
        TextShadow = false;
    }

    public void ApplyJokebearPreset()
    {
        ThemeStyle = OverlayThemeStyle.Jokebear;
        BackgroundOpacity = 0.95f;
        ShowCoverBackdrop = false;
        CoverBackdropOpacity = 0.08f;
        CornerRadius = 14f;
        BorderOpacity = 1.0f;
        UseCustomAccentInPreset = false;
        CustomAccentColor = new Vector4(0.949f, 0.373f, 0.545f, 1f);
        TextShadow = false;
    }

    public void ResetAppearanceToDefault()
    {
        ApplyLightPreset();
        CustomBackgroundColor = OverlayColorPresets.DarkBackground;
        CustomPrimaryTextColor = OverlayColorPresets.DarkInk;
        CustomSecondaryTextColor = OverlayColorPresets.DarkMuted;
        CustomAccentColor = OverlayColorPresets.DefaultAccent;
    }

    private static float ClampFinite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static Vector4 ClampColor(Vector4 value, Vector4 fallback) => new(
        ClampFinite(value.X, 0f, 1f, fallback.X),
        ClampFinite(value.Y, 0f, 1f, fallback.Y),
        ClampFinite(value.Z, 0f, 1f, fallback.Z),
        1f);
}

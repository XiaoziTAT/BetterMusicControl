using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Runtime.InteropServices;

namespace BetterMusicControl.Windows;

internal readonly record struct FaceMetrics(float InkHeight, float Advance)
{
    public static FaceMetrics Default => new(.90f, 1);
}

internal sealed class AdaptiveLayoutEngine
{
    private readonly record struct Inputs(int Width, int Height, float Global, float Dpi,
        int CardWidth, int CardHeight, OverlayThemeStyle Theme, SizingMode Mode,
        float TextOnlyScale, float ReadingScale, OverlayFontSource Source, string Path, FaceMetrics Face);
    private Inputs? previous;
    private Task<FaceMetrics>? pending;
    private FaceMetrics metrics = FaceMetrics.Default;
    private StablePixels primary = new(), secondary = new(), playlist = new();
    private double settleUntil;
    private double nextDpi;
    private float dpi = 1;
    public string Summary { get; private set; } = "";

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    public unsafe bool Update(Configuration config, OverlayVectorTextCache cache, bool force)
    {
        if (config.Sizing == SizingMode.Manual)
        {
            var changed = config.Automatic.HasValue;
            config.Automatic = null;
            previous = null;
            pending = null;
            Summary = "";
            return changed || force;
        }
        var viewport = ImGui.GetMainViewport();
        var size = viewport.Size;
        if (size.X < 320 || size.Y < 240) return false;
        var now = ImGui.GetTime();
        if (force || now >= nextDpi)
        {
            nextDpi = now + .75;
            var handle = (nint)viewport.PlatformHandleRaw;
            if (handle == 0) handle = (nint)viewport.PlatformHandle;
            var winDpi = handle != 0 ? GetDpiForWindow(handle) : 0;
            dpi = winDpi > 0 ? winDpi / 96f : Math.Max(1, viewport.DpiScale);
        }

        var path = cache.ResolveFontPath(config);
        bool newFace = previous is not { } last || config.FontSource != last.Source || path != last.Path;
        if (newFace || force)
        {
            metrics = FaceMetrics.Default;
            pending = cache.SampleFaceAsync(config.FontSource, path);
        }
        if (pending is { IsCompleted: true } task)
        {
            if (task.IsCompletedSuccessfully) metrics = task.Result;
            pending = null;
        }

        var inputs = new Inputs((int)size.X, (int)size.Y, ImGuiHelpers.GlobalScale, dpi,
            config.WindowWidth, config.WindowHeight, config.ThemeStyle, config.Sizing, config.TextOnlyScale,
            config.ReadingScale, config.FontSource, path, metrics);
        var reset = force || newFace || previous?.Mode != config.Sizing || config.Automatic is null;
        if (reset)
        {
            primary = new();
            secondary = new();
            playlist = new();
        }
        else if (previous != inputs)
        {
            // Don't rebuild the atlas for every frame of a window resize.
            settleUntil = now + .25;
        }
        else if (settleUntil <= 0) return false;
        previous = inputs;
        var env = new LayoutInput(inputs.Width, inputs.Height, inputs.Dpi, inputs.Global,
            metrics.InkHeight, metrics.Advance, config.ReadingScale);
        var scale = config.Sizing == SizingMode.TextOnly
            ? config.TextOnlyScale : MathF.Round((float)AdaptiveTypography.WindowScale(env), 2);
        var right = config.ThemeStyle switch
        {
            OverlayThemeStyle.GeminiAnime => 50,
            OverlayThemeStyle.GptDragon => 44,
            _ => 18,
        };
        var lane = (config.WindowWidth - OverlayLayout.ModernTextX - right) * scale;
        var top = config.ThemeStyle == OverlayThemeStyle.Jokebear ? 18 : 10;
        var rows = (config.WindowHeight - top - 26 - 8) * scale;
        var t = AdaptiveTypography.Resolve(env, lane, rows);
        var main = primary.Sample(t.PrimaryPx, now);
        var sub = secondary.Sample(t.SecondaryPx, now);
        var list = playlist.Sample(t.PlaylistPx, now);
        if (!reset && now < settleUntil) return false;
        settleUntil = 0;
        var weight = config.FontSource switch
        {
            OverlayFontSource.GameAxis => .48f,
            OverlayFontSource.NotoSansCjkMedium => .68f,
            OverlayFontSource.NotoSansCjkRegular => .60f,
            _ => .63f,
        };
        weight = MathF.Round(weight + Math.Clamp((20 - main) * .003f, -.02f, .04f), 2);
        var values = new DisplaySettings(scale, main / scale, sub / scale, list / scale, weight);
        Summary = $"缩放 {scale:P0}  ·  主文字 {main} px  ·  副文字 {sub} px  ·  歌单 {list} px";
        if (!force && config.Automatic == values) return false;
        config.Automatic = values;
        return true;
    }
}

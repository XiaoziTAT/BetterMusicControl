using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class OverlayTextRenderer(Configuration config, OverlayPalette palette,
    OverlayFontManager fonts, OverlayVectorTextCache cache)
{
    private int cachedGameAxisAtlasVersion = -1;
    private float cachedGameAxisGlobalScale = -1f;
    private int cachedGameAxisPrimaryReqPx = -1;
    private int cachedGameAxisSecondaryReqPx = -1;
    private float cachedGameAxisPrimaryPx;
    private float cachedGameAxisSecondaryPx;
    private string lastMarqueePrimary = string.Empty;
    private string lastMarqueeSecondary = string.Empty;
    private double marqueeStartedAt;
    private string lastIdleSecondaryMarquee = string.Empty;
    private double idleSecondaryMarqueeStartedAt;

    public IFontHandle? ActiveFont { get; set; }
    public float ViewportHeight { get; set; } = 1080f;
    public double FrameTime { get; set; }
    private IFontHandle? PrimaryFont => fonts.PrimaryFont;
    private IFontHandle? BodyFont => fonts.BodyFont;

    internal VectorTextSpec BuildVectorTextSpec(string text, float fontSize, uint color, bool bold) =>
        VectorTextStyles.Create(config, palette.IsDark, ViewportHeight,
            cache.ResolveFontPath(config), text, fontSize, color, bold);

    internal float MeasureOverlayText(string text, float fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }


        if (config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis)
        {
            var roundedSize = Math.Clamp((int)MathF.Round(fontSize), 8, 96);
            var tuning = VectorRenderTuning.Resolve(
                config,
                palette.IsDark,
                roundedSize,
                ImGui.GetMainViewport().Size.Y);
            var measured = cache.MeasureLineWidthPx(
                text,
                config.FontSource,
                cache.ResolveFontPath(config),
                roundedSize,
                bold: true,
                config.FontWeight,
                tuning.OutlineThicknessPx);
            if (measured > 0.5f)
            {
                return measured;
            }
        }

        var exact = fonts.GetCachedFont(fontSize, preferMediumFallback: true);
        if (exact is { Available: true })
        {
            using var scope = PushFont(exact);
            return ImGui.CalcTextSize(text).X;
        }

        using var fallback = PushFont(PrimaryFont);
        var nativeSize = MathF.Max(1f, ImGui.GetFontSize());
        return ImGui.CalcTextSize(text).X * (fontSize / nativeSize);
    }
    internal void DrawCrispText(ImDrawListPtr draw, ImFontPtr font, float fontSize, Vector2 pos, uint color, string text, float boldOffset = 0f)
    {
        var snapped = new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y));
        var currentSize = MathF.Max(1f, ImGui.GetFontSize());
        var useNative = MathF.Abs(fontSize - currentSize) < 0.01f;
        var renderSize = useNative ? fontSize : fontSize * (font.FontSize / currentSize);
        if (config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha));
                if (useNative)
                {
                    draw.AddText(snapped + new Vector2(1f, 1f), shadowColor, text);
                }
                else
                {
                    draw.AddText(font, renderSize, snapped + new Vector2(1f, 1f), shadowColor, text);
                }
            }
        }

        if (useNative)
        {
            draw.AddText(snapped, color, text);
            if (boldOffset > 0.01f)
            {
                draw.AddText(new Vector2(snapped.X + boldOffset, snapped.Y), color, text);
            }
        }
        else
        {
            draw.AddText(font, renderSize, snapped, color, text);
            if (boldOffset > 0.01f)
            {
                draw.AddText(font, renderSize, new Vector2(snapped.X + boldOffset, snapped.Y), color, text);
            }
        }
    }

    internal void DrawNativeText(ImDrawListPtr draw, Vector2 pos, uint color, string text)
    {
        var snapped = new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y));
        if (config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha));
                draw.AddText(snapped + new Vector2(1f, 1f), shadowColor, text);
            }
        }

        draw.AddText(snapped, color, text);
    }

    internal void PrewarmVectorLine(string text, float fontSize, Vector4 color, bool bold)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var spec = BuildVectorTextSpec(text, fontSize, ImGui.GetColorU32(color), bold);
        cache.TryGetOrQueue(spec, out _);
    }

    internal float DrawMarqueeText(
        ImDrawListPtr draw,
        string text,
        Vector2 pos,
        Vector2 laneSize,
        float fontSize,
        uint color,
        bool bold,
        float elapsed,
        bool isTimedLyric = false,
        float availableDurationSeconds = 0f,
        float? fixedOffset = null,
        bool allowSubpixelY = false,
        IFontHandle? fallbackFont = null)
    {
        if (laneSize.X <= 1f || string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        fontSize = MathF.Max(1f, MathF.Round(fontSize));

        if (config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis)
        {
            var alpha = ((color >> 24) & 0xFFu) / 255f;
            if (alpha <= 0.005f)
            {
                return 0f;
            }

            var spec = BuildVectorTextSpec(text, fontSize, color, bold);

            if (cache.TryGetOrQueue(spec, out var vecEntry) && vecEntry is not null)
            {
                var vecWidth = vecEntry.AdvanceWidth;
                var vecOverflow = MathF.Max(0f, vecWidth - laneSize.X);
                var vecOverflowing = vecOverflow > 0.5f;
                var vecGap = Math.Max(0f, config.MarqueeGap);
                var vecScroll = fixedOffset.HasValue
                    ? new LyricScrollResult(
                        Math.Clamp(fixedOffset.Value, 0f, MathF.Max(0f, vecWidth + vecGap)),
                        0f,
                        0f,
                        0f,
                        0f,
                        isTimedLyric && config.AutoAdaptiveLyricSpeed)
                    : LyricScrollMath.Compute(
                        vecWidth,
                        laneSize.X,
                        fontSize,
                        elapsed,
                        availableDurationSeconds,
                        config.MarqueeSpeed,
                        vecGap,
                        config.AutoAdaptiveLyricSpeed,
                        isTimedLyric);
                var vecOffset = vecScroll.OffsetPx;
                var vecWrap = vecOverflowing && !vecScroll.IsAdaptive;
                // Use sub-pixel DX11 linear sampling while actively scrolling so slow speeds
                // (e.g. 32px/s) glide at true 60/120/144+ FPS instead of 32-FPS 1px stepping;
                // snap to exact integers when stationary for razor-sharp static reading.
                var vecMovingX = vecOverflowing
                    && !fixedOffset.HasValue
                    && (vecScroll.IsAdaptive
                        ? (vecOffset > 0.01f && vecOffset < vecOverflow - 0.01f)
                        : (elapsed > LyricScrollMath.ClassicLeadDelaySeconds));

                // Expand vertical clip by PadPx so rounded outlines and radial shadows never clip.
                var clipPad = vecEntry.PadPx;
                draw.PushClipRect(
                    new Vector2(pos.X, pos.Y - clipPad),
                    new Vector2(pos.X + laneSize.X, pos.Y + laneSize.Y + clipPad),
                    true);
                try
                {
                    var drawX = (vecMovingX ? (pos.X - vecOffset) : MathF.Round(pos.X - vecOffset)) - vecEntry.PadPx;
                    var drawY = (allowSubpixelY ? (pos.Y - vecEntry.TopTrimPx) : MathF.Round(pos.Y - vecEntry.TopTrimPx)) - vecEntry.PadPx;
                    var tint = ColorPack.Rgba(1f, 1f, 1f, alpha);
                    draw.AddImage(
                        vecEntry.Texture.Handle,
                        new Vector2(drawX, drawY),
                        new Vector2(drawX + vecEntry.Width, drawY + vecEntry.Height),
                        Vector2.Zero,
                        Vector2.One,
                        tint);

                    if (vecWrap)
                    {
                        var wrappedX = drawX + (vecMovingX ? (vecWidth + vecGap) : MathF.Round(vecWidth + vecGap));
                        draw.AddImage(
                            vecEntry.Texture.Handle,
                            new Vector2(wrappedX, drawY),
                            new Vector2(wrappedX + vecEntry.Width, drawY + vecEntry.Height),
                            Vector2.Zero,
                            Vector2.One,
                            tint);
                    }
                }
                finally
                {
                    draw.PopClipRect();
                }

                return vecOffset;
            }
        }

        IFontHandle? exactFont;
        if (config.FontSource == OverlayFontSource.GameAxis
            && fallbackFont is { Available: true }
            && ((ReferenceEquals(fallbackFont, PrimaryFont) && MathF.Abs(fontSize - cachedGameAxisPrimaryPx) < 0.5f)
                || (ReferenceEquals(fallbackFont, BodyFont) && MathF.Abs(fontSize - cachedGameAxisSecondaryPx) < 0.5f)))
        {
            exactFont = fallbackFont;
        }
        else
        {
            exactFont = fonts.GetCachedFont(fontSize, preferMediumFallback: bold);
        }

        var exactReady = exactFont is not null && (ReferenceEquals(exactFont, ActiveFont) || exactFont.Available);
        using var cachedFont = PushFontIfDifferent(exactReady ? exactFont : fallbackFont);

        // Apply a small controlled second pass for the native fallback path. Vector text
        // receives the same weight through VectorTextSpec, so both paths stay visually close.
        var fontWeight = Math.Clamp(config.FontWeight, 0f, 1f);
        var boldOffset = config.FontSource == OverlayFontSource.GameAxis
            ? (bold ? 1f : 0f)
            : Math.Clamp((fontWeight - 0.45f) * 0.70f, 0f, 0.38f);
        var useFauxBold = boldOffset > 0.01f;
        var font = ImGui.GetFont();
        var textWidth = exactReady
            ? ImGui.CalcTextSize(text).X + boldOffset
            : ImGui.CalcTextSize(text).X * (fontSize / Math.Max(1f, ImGui.GetFontSize())) + boldOffset;
        var overflowing = textWidth > laneSize.X + 0.5f;
        var gap = Math.Max(0f, config.MarqueeGap);
        var scroll = fixedOffset.HasValue
            ? new LyricScrollResult(
                Math.Clamp(fixedOffset.Value, 0f, MathF.Max(0f, textWidth + gap)),
                0f,
                0f,
                0f,
                0f,
                isTimedLyric && config.AutoAdaptiveLyricSpeed)
            : LyricScrollMath.Compute(
                textWidth,
                laneSize.X,
                fontSize,
                elapsed,
                availableDurationSeconds,
                config.MarqueeSpeed,
                gap,
                config.AutoAdaptiveLyricSpeed,
                isTimedLyric);
        var offset = scroll.OffsetPx;
        var wrap = overflowing && !scroll.IsAdaptive;

        draw.PushClipRect(pos, pos + laneSize, true);
        try
        {
            var origin = new Vector2(pos.X - offset, pos.Y);
            if (exactReady)
            {
                DrawNativeText(draw, origin, color, text);
                if (useFauxBold)
                {
                    draw.AddText(new Vector2(MathF.Round(origin.X) + boldOffset, MathF.Round(origin.Y)), color, text);
                }

                if (wrap)
                {
                    var wrapped = new Vector2(origin.X + textWidth + gap, origin.Y);
                    DrawNativeText(draw, wrapped, color, text);
                    if (useFauxBold)
                    {
                        draw.AddText(new Vector2(MathF.Round(wrapped.X) + boldOffset, MathF.Round(wrapped.Y)), color, text);
                    }
                }
            }
            else
            {
                DrawCrispText(draw, font, fontSize, origin, color, text, useFauxBold ? boldOffset : 0f);

                if (wrap)
                {
                    var wrapped = new Vector2(origin.X + textWidth + gap, origin.Y);
                    DrawCrispText(draw, font, fontSize, wrapped, color, text, useFauxBold ? boldOffset : 0f);
                }
            }
        }
        finally
        {
            draw.PopClipRect();
        }

        return offset;
    }

    internal float UpdateIdleSecondaryMarquee(string text)
    {
        if (!string.Equals(text, lastIdleSecondaryMarquee, StringComparison.Ordinal))
        {
            lastIdleSecondaryMarquee = text;
            idleSecondaryMarqueeStartedAt = FrameTime;
        }

        return (float)Math.Max(0.0, FrameTime - idleSecondaryMarqueeStartedAt);
    }

    internal float UpdateMarquee(string primary, string secondary)
    {
        if (!string.Equals(primary, lastMarqueePrimary, StringComparison.Ordinal)
            || !string.Equals(secondary, lastMarqueeSecondary, StringComparison.Ordinal))
        {
            lastMarqueePrimary = primary;
            lastMarqueeSecondary = secondary;
            marqueeStartedAt = FrameTime;
        }

        return (float)Math.Max(0.0, FrameTime - marqueeStartedAt);
    }

    internal (float PrimaryRaw, float SecondaryRaw) GetPrimaryAndSecondaryRawSizes()
    {
        if (config.FontSource != OverlayFontSource.GameAxis)
        {
            return (fonts.PrimarySizePx, fonts.BodySizePx);
        }

        var atlasVersion = fonts.AtlasVersion;
        var globalScale = ImGuiHelpers.GlobalScale;
        var primaryReq = fonts.PrimarySizePx;
        var secondaryReq = fonts.BodySizePx;
        if (cachedGameAxisAtlasVersion != atlasVersion
            || MathF.Abs(cachedGameAxisGlobalScale - globalScale) > 0.0005f
            || cachedGameAxisPrimaryReqPx != primaryReq
            || cachedGameAxisSecondaryReqPx != secondaryReq)
        {
            var bothReady = PrimaryFont is { Available: true } && BodyFont is { Available: true };
            using (PushFontIfDifferent(PrimaryFont))
            {
                cachedGameAxisPrimaryPx = PrimaryFont is { Available: true } ? ImGui.GetFontSize() : primaryReq;
            }

            using (PushFontIfDifferent(BodyFont))
            {
                cachedGameAxisSecondaryPx = BodyFont is { Available: true } ? ImGui.GetFontSize() : secondaryReq;
            }

            if (bothReady)
            {
                cachedGameAxisAtlasVersion = atlasVersion;
                cachedGameAxisGlobalScale = globalScale;
                cachedGameAxisPrimaryReqPx = primaryReq;
                cachedGameAxisSecondaryReqPx = secondaryReq;
            }
        }

        return (cachedGameAxisPrimaryPx, cachedGameAxisSecondaryPx);
    }

    internal IDisposable PushFontIfDifferent(IFontHandle? handle) =>
        handle is { Available: true } && !ReferenceEquals(handle, ActiveFont)
            ? handle.Push()
            : EmptyScope.Instance;

    internal static IDisposable PushFont(IFontHandle? handle) =>
        handle is { Available: true } ? handle.Push() : EmptyScope.Instance;

    private sealed class EmptyScope : IDisposable
    {
        public static readonly EmptyScope Instance = new();
        public void Dispose() { }
    }
}

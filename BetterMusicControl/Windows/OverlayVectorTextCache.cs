using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using BetterMusicControl.Core;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

internal readonly record struct VectorTextSpec(
    string Text,
    OverlayFontSource FontSource,
    string ResolvedFontPath,
    int SizePx,
    bool Bold,
    uint FillColorRgb,
    int OutlinePxHundredths,
    uint OutlineColorRgba,
    int ShadowOpacityHundredths,
    int SharpnessHundredths,
    int FontWeightHundredths,
    int Supersampling = 3);

internal sealed class VectorTextEntry
{
    public required IDalamudTextureWrap Texture { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int PadPx { get; init; }
    public required float AdvanceWidth { get; init; }
    public required float TopTrimPx { get; init; }
    public long LastUsedFrame;
}

/// <summary>
/// High-precision real-time vector line renderer for overlay lyrics and titles.
/// Renders individual lines off-thread using up to 4x supersampled Windows typography +
/// exact 2D L2 Euclidean Distance Transform (AA-EDT) for mathematically smooth
/// rounded outlines (0.00-3.00 px) and radial soft shadows, then uploads straight-alpha
/// RGBA32 textures directly to GPU via Dalamud ITextureProvider with zero DX11 hooks.
/// </summary>
internal sealed class OverlayVectorTextCache : IDisposable
{
    private const int MaxCacheEntries = 256;
    private const int MaxOversizedEntries = 64;
    private const int MaxFailedEntries = 64;
    private const int MaxConcurrentJobs = 4;
    private const int DisposeDelayFrames = 3;
    private const int MaxOutputWidth = 4096;
    private const float EdtInf = 1e9f;

    private readonly ITextureProvider textureProvider;
    private readonly string dalamudAssetDirectory;
    private readonly Dictionary<VectorTextSpec, VectorTextEntry> cache = [];
    private readonly HashSet<VectorTextSpec> inFlight = [];
    private readonly HashSet<VectorTextSpec> oversizedSpecs = [];
    private readonly HashSet<VectorTextSpec> failedSpecs = [];
    private readonly ConcurrentQueue<CompletedRaster> completedQueue = new();
    private readonly List<(IDalamudTextureWrap Wrap, long DisposeAtFrame)> deferredDisposals = [];
    private readonly object fontLock = new();
    private readonly Dictionary<string, LoadedFontFamily> loadedFonts = new(StringComparer.OrdinalIgnoreCase);

    private static readonly int[] SimplifiedChineseLanguageIds = [0x409, 0x804, 0x4, 0];
    private static readonly int[] CjkCheckLanguageIds = [0x409, 0x804, 0x404, 0x411, 0];
    private static readonly string[] DefaultSystemFontNames = ["Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI"];

    private Bitmap? measureBitmap;
    private Graphics? measureGraphics;
    private StringFormat? measureFormat;
    private FontFamily? cachedDefaultSystemFamily;
    private bool defaultSystemFamilyIsGeneric;
    private bool cachedDefaultSystemCjkCapable;
    private FontFamily? cachedDefaultCjkRegularFamily;
    private PrivateFontCollection? cachedDefaultCjkRegularCollection;
    private FontFamily? cachedDefaultCjkMediumFamily;
    private PrivateFontCollection? cachedDefaultCjkMediumCollection;
    private OverlayFontSource cachedPathSource = (OverlayFontSource)(-1);
    private string cachedPathSystemFile = string.Empty;
    private string cachedPathCustomFile = string.Empty;
    private string cachedResolvedPath = string.Empty;
    private bool hasCachedResolvedPath;

    private long frameCounter;
    private int activeJobs;
    private int fontUsers = 1;
    private int cacheGeneration;
    private bool pendingFontReload;
    private volatile bool disposed;

    public OverlayVectorTextCache(ITextureProvider textureProvider, string dalamudAssetDirectory)
    {
        this.textureProvider = textureProvider;
        this.dalamudAssetDirectory = dalamudAssetDirectory ?? string.Empty;
    }

    public int CachedCount => cache.Count;

    public void Tick()
    {
        if (disposed)
        {
            return;
        }

        frameCounter++;
        if (pendingFontReload && Volatile.Read(ref activeJobs) == 0)
        {
            pendingFontReload = false;
            lock (fontLock)
            {
                DisposeLoadedFontsLocked();
            }
        }

        DrainCompletedOnUiThread();
        DrainDeferredDisposals(forceAll: false);
    }

    /// <summary>
    /// Returns a cached GPU texture for the given text line, or queues an async render
    /// and returns null for the current frame so callers can fall back smoothly.
    /// </summary>
    public bool TryGetOrQueue(VectorTextSpec spec, out VectorTextEntry? entry)
    {
        entry = null;
        if (disposed || string.IsNullOrWhiteSpace(spec.Text) || spec.FontSource == OverlayFontSource.GameAxis)
        {
            return false;
        }

        if ((oversizedSpecs.Count > 0 && oversizedSpecs.Contains(spec))
            || (failedSpecs.Count > 0 && failedSpecs.Contains(spec)))
        {
            return false;
        }

        if (cache.TryGetValue(spec, out var cached))
        {
            cached.LastUsedFrame = frameCounter;
            entry = cached;
            return true;
        }

        // Keep cache-miss queueing in a separate non-inlined method so the lambda's
        // display-class closure is never hoisted onto the hot cache-hit path (0 B/hit).
        QueueRasterize(spec);
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void QueueRasterize(VectorTextSpec spec)
    {
        // Hold new jobs while a font reload is waiting for activeJobs to drain so
        // PrivateFontCollection reload is never starved and stale-font textures are
        // never cached under the new generation.
        if (pendingFontReload || inFlight.Contains(spec) || Volatile.Read(ref activeJobs) >= MaxConcurrentJobs)
        {
            return;
        }

        if (!TryAcquireFontUser())
        {
            return;
        }

        var generation = Volatile.Read(ref cacheGeneration);
        inFlight.Add(spec);
        Interlocked.Increment(ref activeJobs);
        _ = Task.Run(() => RasterizeWorker(spec, generation));
    }

    // A single off-thread measurement per selected face. Use the same fallback family
    // and lifetime guard as the rasterizer. No window or ImGui access on this worker.
    internal Task<FaceMetrics> SampleFaceAsync(OverlayFontSource source, string path)
    {
        if (source == OverlayFontSource.GameAxis || !TryAcquireFontUser())
            return Task.FromResult(FaceMetrics.Default);
        return Task.Run(() =>
        {
            try
            {
                const string sample = "晴空明月歌声";
                var face = GetOrLoadFontFamily(path, sample, source, preferMediumCjk: true);
                lock (fontLock)
                {
                    if (disposed) return FaceMetrics.Default;
                    var style = ResolveAvailableFontStyle(face, source != OverlayFontSource.NotoSansCjkMedium);
                    const int em = 64;
                    using var format = new StringFormat(StringFormat.GenericTypographic);
                    using var outline = new GraphicsPath();
                    outline.AddString(sample + "Aa08", face, (int)style, em, PointF.Empty, format);
                    using var font = new Font(face, em, style, GraphicsUnit.Pixel);
                    using var bitmap = new Bitmap(1, 1);
                    using var graphics = Graphics.FromImage(bitmap);
                    var advance = graphics.MeasureString(sample, font, int.MaxValue, format).Width;
                    return new FaceMetrics(outline.GetBounds().Height / em, advance / (em * sample.Length));
                }
            }
            catch { return FaceMetrics.Default; }
            finally { ReleaseFontUser(); }
        });
    }

    public float MeasureLineWidthPx(
        string text,
        OverlayFontSource fontSource,
        string resolvedFontPath,
        int sizePx,
        bool bold,
        float fontWeight,
        float outlineThicknessPx = 0f)
    {
        if (disposed || string.IsNullOrEmpty(text) || fontSource == OverlayFontSource.GameAxis)
        {
            return 0f;
        }

        if (!TryAcquireFontUser())
        {
            return 0f;
        }

        try
        {
            var clampedSize = Math.Clamp(sizePx, 8, 96);
            var clampedWeight = Math.Clamp(fontWeight, 0f, 1f);
            var clampedOutline = Math.Clamp(outlineThicknessPx, 0f, 3.0f);
            var fontFamily = GetOrLoadFontFamily(
                resolvedFontPath,
                text,
                fontSource,
                preferMediumCjk: fontSource == OverlayFontSource.NotoSansCjkMedium || bold || clampedWeight >= 0.62f);
            var wantsBold = (bold && fontSource != OverlayFontSource.NotoSansCjkMedium)
                || clampedWeight >= 0.72f;

            const int probeSs = 3;
            lock (fontLock)
            {
                if (disposed)
                {
                    return 0f;
                }

                var fontStyle = ResolveAvailableFontStyle(fontFamily, wantsBold);
                var fauxBoldOffsetPx = fontStyle.HasFlag(FontStyle.Bold)
                    ? 0f
                    : Math.Clamp((clampedWeight - 0.45f) * 0.70f, 0f, 0.38f);

                measureBitmap ??= new Bitmap(1, 1, PixelFormat.Format32bppArgb);
                measureGraphics ??= Graphics.FromImage(measureBitmap);
                measureGraphics.TextRenderingHint = TextRenderingHint.AntiAlias;
                measureFormat ??= new StringFormat(StringFormat.GenericTypographic)
                {
                    FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoClip,
                    Trimming = StringTrimming.None,
                };

                using var probeFont = new Font(fontFamily, clampedSize * probeSs, fontStyle, GraphicsUnit.Pixel);
                var sz = measureGraphics.MeasureString(text, probeFont, int.MaxValue, measureFormat);
                var measuredW1x = MathF.Ceiling(sz.Width / probeSs);
                return measuredW1x + fauxBoldOffsetPx + clampedOutline * 2f;
            }
        }
        catch
        {
            return 0f;
        }
        finally
        {
            ReleaseFontUser();
        }
    }

    public void InvalidateFontPath() => hasCachedResolvedPath = false;

    public void Clear(bool reloadFonts = false)
    {
        Interlocked.Increment(ref cacheGeneration);
        hasCachedResolvedPath = false;
        while (completedQueue.TryDequeue(out _))
        {
        }

        foreach (var item in cache.Values)
        {
            deferredDisposals.Add((item.Texture, frameCounter + DisposeDelayFrames));
        }

        cache.Clear();
        inFlight.Clear();
        oversizedSpecs.Clear();
        failedSpecs.Clear();

        if (reloadFonts)
        {
            if (Volatile.Read(ref activeJobs) == 0)
            {
                pendingFontReload = false;
                lock (fontLock)
                {
                    DisposeLoadedFontsLocked();
                }
            }
            else
            {
                pendingFontReload = true;
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Interlocked.Increment(ref cacheGeneration);
        while (completedQueue.TryDequeue(out _))
        {
        }

        foreach (var item in cache.Values)
        {
            item.Texture.Dispose();
        }

        cache.Clear();
        inFlight.Clear();
        oversizedSpecs.Clear();
        failedSpecs.Clear();
        DrainDeferredDisposals(forceAll: true);

        // Wait briefly for in-flight rasterize tasks; atomic ref-counting ensures
        // PrivateFontCollection is never disposed while GDI+ is actively drawing.
        var deadline = Environment.TickCount64 + 600;
        while (Volatile.Read(ref activeJobs) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }

        ReleaseFontUser();
    }

    private bool TryAcquireFontUser()
    {
        while (true)
        {
            var current = Volatile.Read(ref fontUsers);
            if (current <= 0 || disposed)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref fontUsers, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseFontUser()
    {
        if (Interlocked.Decrement(ref fontUsers) == 0)
        {
            lock (fontLock)
            {
                DisposeLoadedFontsLocked();
            }
        }
    }

    private void DisposeLoadedFontsLocked()
    {
        foreach (var loaded in loadedFonts.Values)
        {
            DisposeFontFamilySafe(loaded.Family);
            loaded.Collection?.Dispose();
        }

        loadedFonts.Clear();
        if (!defaultSystemFamilyIsGeneric)
        {
            DisposeFontFamilySafe(cachedDefaultSystemFamily);
        }

        cachedDefaultSystemFamily = null;
        defaultSystemFamilyIsGeneric = false;
        DisposeFontFamilySafe(cachedDefaultCjkRegularFamily);
        cachedDefaultCjkRegularFamily = null;
        cachedDefaultCjkRegularCollection?.Dispose();
        cachedDefaultCjkRegularCollection = null;
        DisposeFontFamilySafe(cachedDefaultCjkMediumFamily);
        cachedDefaultCjkMediumFamily = null;
        cachedDefaultCjkMediumCollection?.Dispose();
        cachedDefaultCjkMediumCollection = null;
        measureFormat?.Dispose();
        measureFormat = null;
        measureGraphics?.Dispose();
        measureGraphics = null;
        measureBitmap?.Dispose();
        measureBitmap = null;
    }

    private static void DisposeFontFamilySafe(FontFamily? family)
    {
        if (family is null)
        {
            return;
        }

        try
        {
            family.Dispose();
        }
        catch
        {
        }
    }

    private static FontStyle ResolveAvailableFontStyle(FontFamily family, bool wantsBold)
    {
        ReadOnlySpan<FontStyle> candidates = wantsBold
            ? [FontStyle.Bold, FontStyle.Regular, FontStyle.Bold | FontStyle.Italic, FontStyle.Italic, FontStyle.Underline, FontStyle.Strikeout]
            : [FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic, FontStyle.Underline, FontStyle.Strikeout];

        foreach (var candidate in candidates)
        {
            try
            {
                if (family.IsStyleAvailable(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return wantsBold ? FontStyle.Bold : FontStyle.Regular;
    }

    public string ResolveFontPath(Configuration config)
    {
        var source = config.FontSource;
        var sysFile = config.SystemFontFile ?? string.Empty;
        var customFile = config.CustomFontPath ?? string.Empty;
        if (hasCachedResolvedPath
            && source == cachedPathSource
            && string.Equals(sysFile, cachedPathSystemFile, StringComparison.Ordinal)
            && string.Equals(customFile, cachedPathCustomFile, StringComparison.Ordinal))
        {
            return cachedResolvedPath;
        }

        var normalizedCustom = OverlayFontManager.NormalizeFontPath(customFile);
        var resolved = source switch
        {
            OverlayFontSource.NotoSansCjkMedium => ResolveDalamudAssetFont("NotoSansCJK-Medium.ttc"),
            OverlayFontSource.NotoSansCjkRegular => ResolveDalamudAssetFont("NotoSansCJK-Regular.ttc"),
            OverlayFontSource.SystemFont => SystemFontCatalog.ResolveSystemFontPath(OverlayFontManager.NormalizeFontPath(sysFile))
                ?? ResolveDalamudAssetFont("NotoSansCJK-Medium.ttc"),
            OverlayFontSource.CustomFile => OverlayFontManager.IsValidFontFile(normalizedCustom)
                ? normalizedCustom
                : ResolveDalamudAssetFont("NotoSansCJK-Medium.ttc"),
            _ => string.Empty,
        };

        cachedPathSource = source;
        cachedPathSystemFile = sysFile;
        cachedPathCustomFile = customFile;
        cachedResolvedPath = resolved;
        hasCachedResolvedPath = true;
        return resolved;
    }

    private string ResolveDalamudAssetFont(string fileName)
    {
        if (!string.IsNullOrWhiteSpace(dalamudAssetDirectory))
        {
            var candidate = Path.Combine(dalamudAssetDirectory, "UIRes", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    private void DrainCompletedOnUiThread()
    {
        // Cap per-frame GPU texture uploads to at most 4 textures AND a 1.2ms budget
        // so switching skins or opening large playlists never causes single-frame DX11 spikes.
        if (completedQueue.IsEmpty)
        {
            return;
        }

        var currentGen = Volatile.Read(ref cacheGeneration);
        var uploaded = 0;
        var startTicks = Stopwatch.GetTimestamp();
        var budgetTicks = (long)(Stopwatch.Frequency * 0.0012);
        while (uploaded < 4 && (uploaded == 0 || Stopwatch.GetTimestamp() - startTicks < budgetTicks) && completedQueue.TryDequeue(out var result))
        {
            if (result.Generation != currentGen)
            {
                continue;
            }

            inFlight.Remove(result.Spec);
            if (disposed)
            {
                continue;
            }

            if (result.Oversized)
            {
                if (oversizedSpecs.Count >= MaxOversizedEntries)
                {
                    oversizedSpecs.Clear();
                }

                oversizedSpecs.Add(result.Spec);
                continue;
            }

            if (result.Failed)
            {
                if (failedSpecs.Count >= MaxFailedEntries)
                {
                    failedSpecs.Clear();
                }

                failedSpecs.Add(result.Spec);
                continue;
            }

            if (result.RgbaBytes is null || result.Width <= 0 || result.Height <= 0)
            {
                continue;
            }

            if (cache.ContainsKey(result.Spec))
            {
                continue;
            }

            try
            {
                var spec = RawImageSpecification.Rgba32(result.Width, result.Height);
                var wrap = textureProvider.CreateFromRaw(spec, result.RgbaBytes, "BMC.VectorText");
                cache[result.Spec] = new VectorTextEntry
                {
                    Texture = wrap,
                    Width = result.Width,
                    Height = result.Height,
                    PadPx = result.PadPx,
                    AdvanceWidth = result.AdvanceWidth,
                    TopTrimPx = result.TopTrimPx,
                    LastUsedFrame = frameCounter,
                };
                uploaded++;
                EvictIfNeeded();
            }
            catch
            {
                if (failedSpecs.Count >= MaxFailedEntries)
                {
                    failedSpecs.Clear();
                }

                failedSpecs.Add(result.Spec);
            }
        }
    }

    private void EvictIfNeeded()
    {
        while (cache.Count > MaxCacheEntries)
        {
            VectorTextSpec? oldestKey = null;
            var oldestFrame = long.MaxValue;
            foreach (var pair in cache)
            {
                if (pair.Value.LastUsedFrame < oldestFrame)
                {
                    oldestFrame = pair.Value.LastUsedFrame;
                    oldestKey = pair.Key;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            var removed = cache[oldestKey.Value];
            cache.Remove(oldestKey.Value);
            deferredDisposals.Add((removed.Texture, frameCounter + DisposeDelayFrames));
        }
    }

    private void DrainDeferredDisposals(bool forceAll)
    {
        for (var i = deferredDisposals.Count - 1; i >= 0; i--)
        {
            var (wrap, disposeAt) = deferredDisposals[i];
            if (forceAll || frameCounter >= disposeAt)
            {
                try
                {
                    wrap.Dispose();
                }
                catch
                {
                }

                deferredDisposals.RemoveAt(i);
            }
        }
    }

    private void RasterizeWorker(VectorTextSpec spec, int generation)
    {
        try
        {
            if (disposed || generation != Volatile.Read(ref cacheGeneration))
            {
                return;
            }

            var rendered = RasterizeLine(spec, generation);
            if (!disposed && generation == Volatile.Read(ref cacheGeneration))
            {
                completedQueue.Enqueue(rendered);
            }
        }
        catch
        {
            if (!disposed && generation == Volatile.Read(ref cacheGeneration))
            {
                completedQueue.Enqueue(new CompletedRaster(spec, null, 0, 0, 0, 0f, 0f, Generation: generation, Failed: true));
            }
        }
        finally
        {
            Interlocked.Decrement(ref activeJobs);
            ReleaseFontUser();
        }
    }

    private CompletedRaster RasterizeLine(VectorTextSpec spec, int generation)
    {
        var fontSizePx = Math.Clamp(spec.SizePx, 8, 96);
        var outlinePx = Math.Clamp(spec.OutlinePxHundredths / 100f, 0f, 3.0f);
        var shadowOpacity = Math.Clamp(spec.ShadowOpacityHundredths / 100f, 0f, 1f);
        var sharpness = Math.Clamp(spec.SharpnessHundredths / 100f, 0.80f, 1.60f);
        var fontWeight = Math.Clamp(spec.FontWeightHundredths / 100f, 0f, 1f);

        var shadowRadius = shadowOpacity > 0.01f ? outlinePx + 2.4f : 0f;
        var shadowOffX = shadowOpacity > 0.01f ? 0.8f : 0f;
        var shadowOffY = shadowOpacity > 0.01f ? 1.4f : 0f;
        var padPx = Math.Max(3, (int)MathF.Ceiling(MathF.Max(outlinePx, shadowRadius + shadowOffY) + 2f));

        var ss = Math.Clamp(spec.Supersampling, 1, 4);
        // GDI+ does not merge the ImGui font fallback chain. A selected system
        // font can therefore render some CJK lyrics as tofu even though the
        // regular ImGui path has Noto Sans CJK available. Use the same CJK
        // fallback for CJK-containing lines when the selected family is not a
        // CJK-capable face.
        var fontFamily = GetOrLoadFontFamily(
            spec.ResolvedFontPath,
            spec.Text,
            spec.FontSource,
            preferMediumCjk: spec.FontSource == OverlayFontSource.NotoSansCjkMedium || spec.Bold || fontWeight >= 0.62f);
        var wantsBold = (spec.Bold && spec.FontSource != OverlayFontSource.NotoSansCjkMedium)
            || fontWeight >= 0.72f;

        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoClip,
            Trimming = StringTrimming.None,
        };

        FontStyle fontStyle;
        float fauxBoldOffsetPx;
        float measuredW1x;
        float measuredH1x;
        int emHeight;
        int cellAscent;
        lock (fontLock)
        {
            fontStyle = ResolveAvailableFontStyle(fontFamily, wantsBold);
            fauxBoldOffsetPx = fontStyle.HasFlag(FontStyle.Bold)
                ? 0f
                : Math.Clamp((fontWeight - 0.45f) * 0.70f, 0f, 0.38f);
            using var probeBmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
            using var probeG = Graphics.FromImage(probeBmp);
            using var probeFont = new Font(fontFamily, fontSizePx * ss, fontStyle, GraphicsUnit.Pixel);
            probeG.TextRenderingHint = TextRenderingHint.AntiAlias;
            var sz = probeG.MeasureString(spec.Text, probeFont, int.MaxValue, format);
            measuredW1x = MathF.Ceiling(sz.Width / ss);
            measuredH1x = MathF.Ceiling(sz.Height / ss);
            emHeight = Math.Max(1, fontFamily.GetEmHeight(fontStyle));
            cellAscent = fontFamily.GetCellAscent(fontStyle);
        }

        // Step down supersampling for long marquee lines so working buffers stay compact,
        // and decline ultra-wide strings (>4096px) so they fall back cleanly to ImGui glyph
        // marquee rendering instead of being truncated mid-sentence.
        var requiredOutW = (int)MathF.Ceiling(measuredW1x + fauxBoldOffsetPx) + padPx * 2 + 2;
        if (requiredOutW > MaxOutputWidth)
        {
            return new CompletedRaster(spec, null, 0, 0, 0, 0f, 0f, Generation: generation, Oversized: true);
        }

        if (measuredW1x > 2000f)
        {
            ss = 1;
        }
        else if (measuredW1x > 900f)
        {
            ss = 2;
        }
        else if (fontSizePx <= 16 && measuredW1x <= 520f)
        {
            // Promote small UI/playlist text (12-16px) to 4x supersampling (16 samples/px)
            // for razor-sharp small CJK & Latin strokes without changing font size.
            ss = 4;
        }

        var outW = Math.Clamp(requiredOutW, padPx * 2 + 4, MaxOutputWidth);
        var outH = Math.Clamp((int)MathF.Ceiling(measuredH1x) + padPx * 2 + 2, padPx * 2 + 8, 256);
        var wSS = outW * ss;
        var hSS = outH * ss;
        var padSS = padPx * ss;

        // Compute top leading trim so rendered text aligns naturally with ImGui's [y, y + fontSize] box.
        var ascentPx = fontSizePx * (cellAscent / (float)emHeight);
        var topTrimPx = MathF.Max(0f, (measuredH1x - fontSizePx) * 0.32f + MathF.Max(0f, ascentPx - fontSizePx) * 0.25f);

        var pixelCount = wSS * hSS;
        var alphaSS = ArrayPool<byte>.Shared.Rent(pixelCount);
        float[]? distSq = null;
        try
        {
            using (var bmp = new Bitmap(wSS, hSS, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias;
                    lock (fontLock)
                    {
                        using var font = new Font(fontFamily, fontSizePx * ss, fontStyle, GraphicsUnit.Pixel);
                        g.DrawString(spec.Text, font, Brushes.White, new PointF(padSS, padSS), format);
                        if (fauxBoldOffsetPx > 0.01f)
                        {
                            g.DrawString(
                                spec.Text,
                                font,
                                Brushes.White,
                                new PointF(padSS + fauxBoldOffsetPx * ss, padSS),
                                format);
                        }
                    }
                }

                ExtractAlphaChannel(bmp, alphaSS);
            }

            var hasOutline = outlinePx > 0.01f;
            var hasShadow = shadowOpacity > 0.01f;
            if (hasOutline || hasShadow)
            {
                distSq = ComputeEuclideanDistanceSquared(alphaSS, wSS, hSS);
            }

            var fillR = ((spec.FillColorRgb >> 16) & 0xFFu) / 255f;
            var fillG = ((spec.FillColorRgb >> 8) & 0xFFu) / 255f;
            var fillB = ((spec.FillColorRgb) & 0xFFu) / 255f;

            var outlineR = ((spec.OutlineColorRgba >> 16) & 0xFFu) / 255f;
            var outlineG = ((spec.OutlineColorRgba >> 8) & 0xFFu) / 255f;
            var outlineB = ((spec.OutlineColorRgba) & 0xFFu) / 255f;
            var outlineMaxA = ((spec.OutlineColorRgba >> 24) & 0xFFu) / 255f;

            var outlineRadiusSS = outlinePx * ss;
            var maxOutlineR = outlineRadiusSS + 0.85f;
            var maxOutlineRSq = maxOutlineR * maxOutlineR;
            var outlineEdge = outlineRadiusSS + 0.55f;

            var shadowRadiusSS = MathF.Max(1f, shadowRadius * ss);
            var shadowRadiusSSSq = shadowRadiusSS * shadowRadiusSS;
            var invShadowRadiusSS = 1f / shadowRadiusSS;
            var shadowOffXSS = (int)MathF.Round(shadowOffX * ss);
            var shadowOffYSS = (int)MathF.Round(shadowOffY * ss);
            var ssArea = (float)(ss * ss);

            var rgba = new byte[outW * outH * 4];
            for (var oy = 0; oy < outH; oy++)
            {
                var baseSy = oy * ss;
                var rowDst = oy * outW * 4;
                for (var ox = 0; ox < outW; ox++)
                {
                    var baseSx = ox * ss;
                    var sumFill = 0;
                    float sumPr = 0f, sumPg = 0f, sumPb = 0f, sumPa = 0f;

                    for (var dy = 0; dy < ss; dy++)
                    {
                        var sy = baseSy + dy;
                        var rowSrc = sy * wSS;
                        var shY = sy - shadowOffYSS;
                        var shYValid = hasShadow && (uint)shY < (uint)hSS;
                        var shRow = shYValid ? shY * wSS : 0;

                        for (var dx = 0; dx < ss; dx++)
                        {
                            var sx = baseSx + dx;
                            var idx = rowSrc + sx;
                            var rawByte = alphaSS[idx];
                            sumFill += rawByte;
                            if (distSq is null || rawByte == 255) continue;
                            float pr = 0f, pg = 0f, pb = 0f, pa = 0f;

                            if (shYValid && distSq is not null)
                            {
                                var shX = sx - shadowOffXSS;
                                if ((uint)shX < (uint)wSS)
                                {
                                    var dSqSh = distSq[shRow + shX];
                                    if (dSqSh < shadowRadiusSSSq)
                                    {
                                        var dSh = MathF.Sqrt(dSqSh);
                                        var u = Math.Clamp(1f - dSh * invShadowRadiusSS, 0f, 1f);
                                        pa = u * u * (3f - 2f * u) * shadowOpacity;
                                    }
                                }
                            }

                            if (hasOutline && distSq is not null)
                            {
                                var dSq = distSq[idx];
                                if (dSq < maxOutlineRSq)
                                {
                                    var d = MathF.Sqrt(dSq);
                                    var outA = Math.Clamp(outlineEdge - d, 0f, 1f) * outlineMaxA;
                                    if (outA > 0f)
                                    {
                                        var inv = 1f - outA;
                                        pr = outlineR * outA + pr * inv;
                                        pg = outlineG * outA + pg * inv;
                                        pb = outlineB * outA + pb * inv;
                                        pa = outA + pa * inv;
                                    }
                                }
                            }

                            var remaining = 1f - rawByte / 255f;
                            sumPr += pr * remaining;
                            sumPg += pg * remaining;
                            sumPb += pb * remaining;
                            sumPa += pa * remaining;
                        }
                    }

                    // Sharpen the final glyph edge, not each supersample. Scale
                    // the visible part of the outline/shadow without sharpening it.
                    var coverage = sumFill / (255f * ssArea);
                    var fill = VectorRenderTuning.ShapeCoverage(coverage, sharpness);
                    var dstIdx = rowDst + ox * 4;
                    if (sumPa == 0f)
                    {
                        // Retain fill RGB even when alpha is zero for subpixel scrolling.
                        rgba[dstIdx] = (byte)(spec.FillColorRgb >> 16);
                        rgba[dstIdx + 1] = (byte)(spec.FillColorRgb >> 8);
                        rgba[dstIdx + 2] = (byte)spec.FillColorRgb;
                        rgba[dstIdx + 3] = (byte)MathF.Round(fill * 255f);
                        continue;
                    }
                    var background = coverage < 1f ? (1f - fill) / ((1f - coverage) * ssArea) : 0f;
                    var avgA = sumPa * background + fill;
                    if (avgA > 1e-4f)
                    {
                        var toByte = 255f / avgA;
                        rgba[dstIdx] = (byte)Math.Clamp((int)MathF.Round((sumPr * background + fillR * fill) * toByte), 0, 255);
                        rgba[dstIdx + 1] = (byte)Math.Clamp((int)MathF.Round((sumPg * background + fillG * fill) * toByte), 0, 255);
                        rgba[dstIdx + 2] = (byte)Math.Clamp((int)MathF.Round((sumPb * background + fillB * fill) * toByte), 0, 255);
                        rgba[dstIdx + 3] = (byte)Math.Clamp((int)MathF.Round(avgA * 255f), 0, 255);
                    }
                }
            }

            var advanceWidth = MathF.Min(measuredW1x + fauxBoldOffsetPx, MaxOutputWidth - padPx * 2);
            return new CompletedRaster(spec, rgba, outW, outH, padPx, advanceWidth, topTrimPx, Generation: generation);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(alphaSS);
            if (distSq is not null)
            {
                ArrayPool<float>.Shared.Return(distSq);
            }
        }
    }

    private static unsafe void ExtractAlphaChannel(Bitmap bmp, byte[] alphaOut)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var basePtr = (byte*)data.Scan0;
            var stride = data.Stride;
            var w = bmp.Width;
            var h = bmp.Height;
            for (var y = 0; y < h; y++)
            {
                var row = basePtr + y * stride;
                var dstRow = y * w;
                for (var x = 0; x < w; x++)
                {
                    // Format32bppArgb stores bytes in B, G, R, A order in memory.
                    alphaOut[dstRow + x] = row[x * 4 + 3];
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>
    /// Exact O(W * H) separable Felzenszwalb-Huttenlocher 2D Euclidean Distance Transform
    /// with subpixel boundary seeding from the anti-aliased glyph alpha mask.
    /// Returns a pooled float[] buffer that callers MUST return to ArrayPool&lt;float&gt;.Shared.
    /// </summary>
    private static float[] ComputeEuclideanDistanceSquared(byte[] alpha, int width, int height)
    {
        var n = width * height;
        var grid = ArrayPool<float>.Shared.Rent(n);
        for (var i = 0; i < n; i++)
        {
            var b = alpha[i];
            if (b >= 128)
            {
                grid[i] = 0f;
            }
            else if (b > 5)
            {
                var d0 = 0.5f - b * (1f / 255f);
                grid[i] = d0 * d0;
            }
            else
            {
                grid[i] = EdtInf;
            }
        }

        var maxDim = Math.Max(width, height);
        var f = ArrayPool<float>.Shared.Rent(maxDim);
        var d = ArrayPool<float>.Shared.Rent(maxDim);
        var v = ArrayPool<int>.Shared.Rent(maxDim);
        var z = ArrayPool<float>.Shared.Rent(maxDim + 1);
        try
        {
            // Pass 1: Horizontal
            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                Array.Copy(grid, row, f, 0, width);
                Transform1D(f, d, width, v, z);
                Array.Copy(d, 0, grid, row, width);
            }

            // Pass 2: Vertical
            for (var x = 0; x < width; x++)
            {
                for (var y = 0; y < height; y++)
                {
                    f[y] = grid[y * width + x];
                }

                Transform1D(f, d, height, v, z);
                for (var y = 0; y < height; y++)
                {
                    grid[y * width + x] = d[y];
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(f);
            ArrayPool<float>.Shared.Return(d);
            ArrayPool<int>.Shared.Return(v);
            ArrayPool<float>.Shared.Return(z);
        }

        return grid;
    }

    private static void Transform1D(float[] f, float[] d, int n, int[] v, float[] z)
    {
        var k = 0;
        v[0] = 0;
        z[0] = float.NegativeInfinity;
        z[1] = float.PositiveInfinity;

        for (var q = 1; q < n; q++)
        {
            float s;
            while (true)
            {
                var r = v[k];
                s = ((f[q] + (float)q * q) - (f[r] + (float)r * r)) / (2f * (q - r));
                if (s <= z[k])
                {
                    k--;
                }
                else
                {
                    break;
                }
            }

            k++;
            v[k] = q;
            z[k] = s;
            z[k + 1] = float.PositiveInfinity;
        }

        k = 0;
        for (var q = 0; q < n; q++)
        {
            while (z[k + 1] < q)
            {
                k++;
            }

            var r = v[k];
            var dx = q - r;
            d[q] = dx * dx + f[r];
        }
    }

    private FontFamily GetOrLoadFontFamily(
        string fontPath,
        string text,
        OverlayFontSource fontSource,
        bool preferMediumCjk)
    {
        var isBundledCjk = fontSource is OverlayFontSource.NotoSansCjkMedium or OverlayFontSource.NotoSansCjkRegular;
        var needsCjk = !isBundledCjk && ContainsCjk(text);

        // Fast path: check in-memory loadedFonts BEFORE touching the filesystem (no File.Exists on cache hit).
        lock (fontLock)
        {
            if (string.IsNullOrWhiteSpace(fontPath))
            {
                var defFamily = GetOrInitDefaultSystemFamilyLocked();
                return needsCjk && !cachedDefaultSystemCjkCapable
                    ? GetDefaultCjkFamily(preferMediumCjk)
                    : defFamily;
            }

            if (loadedFonts.TryGetValue(fontPath, out var existing))
            {
                return needsCjk && !existing.IsCjkCapable
                    ? GetDefaultCjkFamily(preferMediumCjk)
                    : existing.Family;
            }
        }

        // Cache miss: perform filesystem check + PrivateFontCollection.AddFontFile OUTSIDE fontLock
        // so UI-thread MeasureLineWidthPx never stalls on a 20MB CJK TTC load.
        LoadedFontFamily? newlyLoaded = null;
        if (File.Exists(fontPath))
        {
            try
            {
                var pfc = new PrivateFontCollection();
                pfc.AddFontFile(fontPath);
                var families = pfc.Families;
                if (families.Length > 0)
                {
                    var picked = families.FirstOrDefault(IsSimplifiedChineseFace)
                        ?? families.FirstOrDefault(f => !f.Name.StartsWith("@", StringComparison.Ordinal))
                        ?? families[0];

                    foreach (var other in families)
                    {
                        if (!ReferenceEquals(other, picked))
                        {
                            DisposeFontFamilySafe(other);
                        }
                    }

                    var cjkCapable = isBundledCjk || LooksCjkCapable(picked);
                    newlyLoaded = new LoadedFontFamily(pfc, picked, cjkCapable);
                }
                else
                {
                    pfc.Dispose();
                }
            }
            catch
            {
            }
        }

        lock (fontLock)
        {
            if (newlyLoaded is not null)
            {
                if (disposed)
                {
                    DisposeFontFamilySafe(newlyLoaded.Family);
                    newlyLoaded.Collection?.Dispose();
                }
                else if (loadedFonts.TryGetValue(fontPath, out var raced))
                {
                    DisposeFontFamilySafe(newlyLoaded.Family);
                    newlyLoaded.Collection?.Dispose();
                    return needsCjk && !raced.IsCjkCapable
                        ? GetDefaultCjkFamily(preferMediumCjk)
                        : raced.Family;
                }
                else
                {
                    loadedFonts[fontPath] = newlyLoaded;
                    return needsCjk && !newlyLoaded.IsCjkCapable
                        ? GetDefaultCjkFamily(preferMediumCjk)
                        : newlyLoaded.Family;
                }
            }

            var fallback = GetOrInitDefaultSystemFamilyLocked();
            return needsCjk && !cachedDefaultSystemCjkCapable
                ? GetDefaultCjkFamily(preferMediumCjk)
                : fallback;
        }
    }

    private FontFamily GetOrInitDefaultSystemFamilyLocked()
    {
        if (cachedDefaultSystemFamily is not null)
        {
            return cachedDefaultSystemFamily;
        }

        cachedDefaultSystemFamily = GetDefaultSystemFamily();
        cachedDefaultSystemCjkCapable = LooksCjkCapable(cachedDefaultSystemFamily);
        return cachedDefaultSystemFamily;
    }

    private FontFamily GetDefaultCjkFamily(bool preferMedium)
    {
        if (preferMedium && cachedDefaultCjkMediumFamily is not null)
        {
            return cachedDefaultCjkMediumFamily;
        }

        if (!preferMedium && cachedDefaultCjkRegularFamily is not null)
        {
            return cachedDefaultCjkRegularFamily;
        }

        var fileName = preferMedium ? "NotoSansCJK-Medium.ttc" : "NotoSansCJK-Regular.ttc";
        var path = string.IsNullOrWhiteSpace(dalamudAssetDirectory)
            ? string.Empty
            : Path.Combine(dalamudAssetDirectory, "UIRes", fileName);
        if (!File.Exists(path) && preferMedium)
        {
            path = string.IsNullOrWhiteSpace(dalamudAssetDirectory)
                ? string.Empty
                : Path.Combine(dalamudAssetDirectory, "UIRes", "NotoSansCJK-Regular.ttc");
        }

        if (!File.Exists(path))
        {
            return GetOrInitDefaultSystemFamilyLocked();
        }

        try
        {
            var collection = new PrivateFontCollection();
            collection.AddFontFile(path);
            var families = collection.Families;
            if (families.Length > 0)
            {
                var picked = families.FirstOrDefault(IsSimplifiedChineseFace)
                    ?? families.FirstOrDefault(f => !f.Name.StartsWith("@", StringComparison.Ordinal))
                    ?? families[0];
                foreach (var family in families)
                {
                    if (!ReferenceEquals(family, picked))
                    {
                        DisposeFontFamilySafe(family);
                    }
                }

                if (preferMedium)
                {
                    cachedDefaultCjkMediumCollection = collection;
                    cachedDefaultCjkMediumFamily = picked;
                }
                else
                {
                    cachedDefaultCjkRegularCollection = collection;
                    cachedDefaultCjkRegularFamily = picked;
                }

                return picked;
            }

            collection.Dispose();
        }
        catch
        {
        }

        return GetOrInitDefaultSystemFamilyLocked();
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var character in text)
        {
            if (character is >= '\u3400' and <= '\u9FFF'
                or >= '\uF900' and <= '\uFAFF'
                or >= '\u3000' and <= '\u30FF'
                or >= '\uAC00' and <= '\uD7AF'
                or >= '\u1100' and <= '\u11FF'
                or >= '\u3130' and <= '\u318F'
                or >= '\uFF00' and <= '\uFFEF')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSimplifiedChineseFace(FontFamily family)
    {
        // 0x409 is en-US and exposes the stable Source Han Sans SC family name even
        // when FontFamily.Name returns the current Windows UI-language name. The
        // additional LCIDs cover systems whose font name table is localized.
        foreach (var languageId in SimplifiedChineseLanguageIds)
        {
            string name;
            try
            {
                name = family.GetName(languageId);
            }
            catch
            {
                continue;
            }

            if (name.Contains(" SC", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Simplified", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Hans", StringComparison.OrdinalIgnoreCase)
                || name.Contains("简", StringComparison.Ordinal)
                || name.Contains("简体", StringComparison.Ordinal))
            {
                return !name.Contains("HW", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static bool LooksCjkCapable(FontFamily family)
    {
        // On Chinese/Japanese/Korean Windows, FontFamily.Name returns the
        // localized name (e.g. "思源黑体" or "微软雅黑") rather than the
        // English name ("Source Han Sans SC" / "Microsoft YaHei"). Check both
        // en-US (0x409) and localized names so CJK-capable fonts are never
        // erroneously downgraded to the Regular CJK fallback.
        foreach (var languageId in CjkCheckLanguageIds)
        {
            string name;
            try
            {
                name = languageId == 0 ? family.Name : family.GetName(languageId);
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name.Contains("CJK", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Noto", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Han", StringComparison.OrdinalIgnoreCase)
                || name.Contains("YaHei", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Sim", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Song", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Ming", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Jheng", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PingFang", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Meiryo", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Gothic", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Unicode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("WenQuanYi", StringComparison.OrdinalIgnoreCase)
                || name.Contains("DengXian", StringComparison.OrdinalIgnoreCase)
                || name.Contains("HarmonyOS", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MiSans", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Sarasa", StringComparison.OrdinalIgnoreCase)
                || name.Contains("思源", StringComparison.Ordinal)
                || name.Contains("微软雅黑", StringComparison.Ordinal)
                || name.Contains("微軟正黑", StringComparison.Ordinal)
                || name.Contains("黑体", StringComparison.Ordinal)
                || name.Contains("黑體", StringComparison.Ordinal)
                || name.Contains("宋体", StringComparison.Ordinal)
                || name.Contains("宋體", StringComparison.Ordinal)
                || name.Contains("楷体", StringComparison.Ordinal)
                || name.Contains("仿宋", StringComparison.Ordinal)
                || name.Contains("等线", StringComparison.Ordinal)
                || name.Contains("苹方", StringComparison.Ordinal)
                || name.Contains("蘋方", StringComparison.Ordinal)
                || name.Contains("华文", StringComparison.Ordinal)
                || name.Contains("方正", StringComparison.Ordinal)
                || name.Contains("冬青", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private FontFamily GetDefaultSystemFamily()
    {
        foreach (var name in DefaultSystemFontNames)
        {
            try
            {
                defaultSystemFamilyIsGeneric = false;
                return new FontFamily(name);
            }
            catch
            {
            }
        }

        defaultSystemFamilyIsGeneric = true;
        return FontFamily.GenericSansSerif;
    }

    private sealed record LoadedFontFamily(PrivateFontCollection? Collection, FontFamily Family, bool IsCjkCapable);

    private sealed record CompletedRaster(
        VectorTextSpec Spec,
        byte[]? RgbaBytes,
        int Width,
        int Height,
        int PadPx,
        float AdvanceWidth,
        float TopTrimPx,
        int Generation = 0,
        bool Oversized = false,
        bool Failed = false);
}

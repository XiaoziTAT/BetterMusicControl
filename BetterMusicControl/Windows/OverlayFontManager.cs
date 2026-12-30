using System.Text.Unicode;
using BetterMusicControl.Core;
using Dalamud;
using Dalamud.Interface;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;

namespace BetterMusicControl.Windows;

/// <summary>
/// Manages an isolated Dalamud FontAtlas with an integer-pixel font handle cache
/// and FontScaleMode.UndoGlobalScale so text always renders at exact 1:1 rasterized
/// pixels regardless of Dalamud's global font scale (80% - 300%), without initializing
/// OmenTools or impacting other plugins.
/// </summary>
internal sealed class OverlayFontManager : IDisposable
{
    private static readonly ushort[] MusicGlyphRanges = BuildMusicGlyphRanges();
    private static readonly string[] ValidFontExtensions = [".ttf", ".otf", ".ttc"];

    private const int AtlasDisposeDelayFrames = 3;

    private readonly IUiBuilder uiBuilder;
    private readonly Dictionary<(int SizePx, bool PreferMedium, int WeightHundredths), IFontHandle> fontCache = [];
    private readonly List<(IFontAtlas Atlas, IFontHandle[] Handles, long DisposeAfterFrame)> deferredAtlasDisposals = [];

    private IFontAtlas? isolatedAtlas;
    private IFontHandle? primaryFont;
    private IFontHandle? titleFont;
    private IFontHandle? bodyFont;
    private IFontHandle? smallFont;
    private IFontHandle? playlistHeaderFont;
    private IFontHandle? playlistTitleFont;
    private IFontHandle? playlistSubFont;

    private int primarySizePx = 21;
    private int titleSizePx = 18;
    private int bodySizePx = 14;
    private int smallSizePx = 12;
    private int playlistHeaderSizePx = 19;
    private int playlistTitleSizePx = 15;
    private int playlistSubSizePx = 12;

    private FontSignature currentSignature;
    private float lastGlobalScale = -1f;
    private bool selectionInitialized;
    private bool pendingRebuild;
    private double pendingRebuildAt;
    private bool resetRequested;
    private volatile bool buildRequested;
    private volatile bool buildInProgress;
    private Task? activeBuildTask;
    private volatile Exception? buildError;
    private long frameCounter;
    private bool statusSettled;
    private bool handlesDirty = true;
    private bool disposed;

    public OverlayFontManager(IUiBuilder uiBuilder)
    {
        this.uiBuilder = uiBuilder;
        lastGlobalScale = ImGuiHelpers.GlobalScale;
        isolatedAtlas = CreateIsolatedAtlas();
    }

    public IFontHandle? PrimaryFont => primaryFont;
    public IFontHandle? TitleFont => titleFont;
    public IFontHandle? BodyFont => bodyFont;
    public IFontHandle? SmallFont => smallFont;
    public IFontHandle? PlaylistHeaderFont => playlistHeaderFont;
    public IFontHandle? PlaylistTitleFont => playlistTitleFont;
    public IFontHandle? PlaylistSubFont => playlistSubFont;

    public int PrimarySizePx => primarySizePx;
    public int TitleSizePx => titleSizePx;
    public int BodySizePx => bodySizePx;
    public int SmallSizePx => smallSizePx;
    public int PlaylistHeaderSizePx => playlistHeaderSizePx;
    public int PlaylistTitleSizePx => playlistTitleSizePx;
    public int PlaylistSubSizePx => playlistSubSizePx;

    public bool IsReady =>
        primaryFont?.Available == true
        && titleFont?.Available == true
        && bodyFont?.Available == true
        && smallFont?.Available == true
        && playlistHeaderFont?.Available == true
        && playlistTitleFont?.Available == true
        && playlistSubFont?.Available == true;

    internal bool HasPendingRebuild => pendingRebuild || resetRequested;

    internal int AtlasVersion { get; private set; }

    public string StatusMessage { get; private set; } = "初始化中…";

    /// <summary>
    /// Gets or queues a font rasterized at the exact rounded integer pixel size.
    /// </summary>
    internal IFontHandle? GetCachedFont(float sizePx, bool preferMediumFallback = false)
    {
        if (disposed)
        {
            return null;
        }

        var roundedSize = Math.Clamp((int)MathF.Round(sizePx), 1, 256);
        return GetOrCreateFont(roundedSize, preferMediumFallback);
    }

    /// <summary>
    /// Pre-registers a batch of integer pixel sizes so they build together in one pass.
    /// </summary>
    internal void PrewarmFonts(IEnumerable<float> sizes, bool preferMediumFallback = false)
    {
        if (disposed)
        {
            return;
        }

        foreach (var size in sizes)
        {
            var rounded = Math.Clamp((int)MathF.Round(size), 1, 256);
            GetOrCreateFont(rounded, preferMediumFallback);
        }
    }

    public void EnsureBuilt(Configuration config, bool forceReload = false)
    {
        var signature = FontSignature.FromConfig(config);
        if (forceReload || !selectionInitialized || !signature.Equals(currentSignature))
        {
            ApplySignature(signature, forceFaceReset: forceReload);
            return;
        }

        pendingRebuild = false;
        RefreshNamedHandles();
        StartBuildIfNeeded();
        UpdateStatus();
    }

    public void RequestRebuildDebounced(Configuration config, double nowSeconds, double delaySeconds = 0.25)
    {
        var signature = FontSignature.FromConfig(config);
        if (selectionInitialized && signature.Equals(currentSignature))
        {
            pendingRebuild = false;
            return;
        }

        pendingRebuild = true;
        pendingRebuildAt = nowSeconds + delaySeconds;
    }

    public void Tick(Configuration config, double nowSeconds)
    {
        if (disposed)
        {
            return;
        }

        frameCounter++;
        DrainDeferredAtlasDisposals(forceAll: false);

        // Detect Dalamud global font scale changes immediately so UndoGlobalScale
        // stays locked 1:1 with zero stretching even at 200% - 300% global scale.
        var currentGlobalScale = ImGuiHelpers.GlobalScale;
        if (currentGlobalScale > 0.01f && MathF.Abs(currentGlobalScale - lastGlobalScale) > 0.001f)
        {
            lastGlobalScale = currentGlobalScale;
            buildRequested = true;
        }

        if (pendingRebuild && nowSeconds >= pendingRebuildAt)
        {
            pendingRebuild = false;
            ApplySignature(FontSignature.FromConfig(config));
        }

        if (!resetRequested && fontCache.Count > 28)
        {
            resetRequested = true;
            buildRequested = true;
        }

        if (resetRequested && !buildInProgress)
        {
            ResetAtlasOnUiThread();
            handlesDirty = true;
            statusSettled = false;
        }

        // Register all named font handles on the fresh atlas BEFORE kicking off BuildFontsAsync
        // so we never build an empty atlas or mutate it concurrently during FreeType rasterization.
        if (handlesDirty && !resetRequested)
        {
            handlesDirty = false;
            RefreshNamedHandles();
            statusSettled = false;
        }

        if (buildRequested && !buildInProgress && !resetRequested)
        {
            StartBuildIfNeeded();
            statusSettled = false;
        }

        if (!statusSettled || buildInProgress || buildRequested || resetRequested || pendingRebuild)
        {
            UpdateStatus();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        pendingRebuild = false;
        resetRequested = false;
        buildRequested = false;

        DrainDeferredAtlasDisposals(forceAll: true);

        var pendingTask = activeBuildTask;
        if (pendingTask is not null && !pendingTask.IsCompleted)
        {
            try
            {
                pendingTask.Wait(2500);
            }
            catch
            {
            }
        }

        if (pendingTask is not null && !pendingTask.IsCompleted)
        {
            // Never free native ImFontAtlas memory while FreeType is still rasterizing into it.
            var handlesToDispose = fontCache.Values.ToArray();
            var atlasToDispose = isolatedAtlas;
            fontCache.Clear();
            ClearNamedHandles();
            if (atlasToDispose is not null)
            {
                atlasToDispose.RebuildRecommend -= OnAtlasRebuildRecommended;
            }

            isolatedAtlas = null;
            _ = pendingTask.ContinueWith(
                _ =>
                {
                    foreach (var handle in handlesToDispose)
                    {
                        try
                        {
                            handle.Dispose();
                        }
                        catch
                        {
                        }
                    }

                    try
                    {
                        atlasToDispose?.Dispose();
                    }
                    catch
                    {
                    }
                },
                TaskScheduler.Default);
            return;
        }

        DisposeAtlasOnUiThread();
        DrainDeferredAtlasDisposals(forceAll: true);
    }

    public static string NormalizeFontPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Trim('"', '\'').Trim();
    }

    public static bool IsValidFontFile(string? path)
    {
        var trimmed = NormalizeFontPath(path);
        if (trimmed.Length == 0)
        {
            return false;
        }

        var ext = Path.GetExtension(trimmed);
        return ValidFontExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) && File.Exists(trimmed);
    }

    private IFontAtlas CreateIsolatedAtlas()
    {
        // Use isGlobalScaled: true so Dalamud's FontScaleMode.UndoGlobalScale
        // actively cancels ImGui's global font scale (even at 200%-300%) for exact 1:1 rendering.
        var atlas = uiBuilder.CreateFontAtlas(
            FontAtlasAutoRebuildMode.Disable,
            true,
            "BetterMusicControl.HD");
        atlas.RebuildRecommend += OnAtlasRebuildRecommended;
        return atlas;
    }

    private void OnAtlasRebuildRecommended()
    {
        if (!disposed)
        {
            buildRequested = true;
        }
    }

    private void ApplySignature(FontSignature signature, bool forceFaceReset = false)
    {
        if (disposed)
        {
            return;
        }

        var hadSelection = selectionInitialized;
        // FontWeight only affects FreeType atlas selection when NotoSansCjkRegular crosses
        // the 0.62 Regular/Medium boundary; other sources simulate weight at draw/vector time.
        var assetWeightChanged = signature.Source == OverlayFontSource.NotoSansCjkRegular
            && (signature.FontWeight < 0.62f) != (currentSignature.FontWeight < 0.62f);
        var faceChanged = forceFaceReset
            || (hadSelection
                && (signature.Source != currentSignature.Source
                    || !string.Equals(signature.ResolvedFilePath, currentSignature.ResolvedFilePath, StringComparison.OrdinalIgnoreCase)
                    || assetWeightChanged));

        currentSignature = signature;
        selectionInitialized = true;
        pendingRebuild = false;
        buildError = null;
        statusSettled = false;
        handlesDirty = false;
        StatusMessage = "正在构建高清字体图集…";

        var scale = signature.UiScale;
        primarySizePx = Math.Clamp((int)MathF.Round(signature.PrimarySizePx * scale), 1, 256);
        titleSizePx = Math.Clamp((int)MathF.Round(Math.Clamp(signature.PrimarySizePx * 0.86f, 12f, 32f) * scale), 1, 256);
        bodySizePx = Math.Clamp((int)MathF.Round(signature.SecondarySizePx * scale), 1, 256);
        smallSizePx = Math.Clamp((int)MathF.Round(Math.Clamp(signature.SecondarySizePx * 0.86f, 10f, 20f) * scale), 1, 256);
        playlistHeaderSizePx = Math.Clamp((int)MathF.Round(Math.Clamp(signature.PlaylistSizePx * 1.24f, 13f, 32f) * scale), 1, 256);
        playlistTitleSizePx = Math.Clamp((int)MathF.Round(signature.PlaylistSizePx * scale), 1, 256);
        playlistSubSizePx = Math.Clamp((int)MathF.Round(Math.Clamp(signature.PlaylistSizePx * 0.80f, 10f, 22f) * scale), 1, 256);

        if (faceChanged || fontCache.Count > 24)
        {
            // Never dispose the active IFontAtlas synchronously mid-Draw() (OverlayWindow and
            // PlaylistWindow may have already emitted ImGui draw commands referencing it on
            // this frame). Defer atlas swap to the start of the next Tick() before WindowSystem.Draw().
            resetRequested = true;
            buildRequested = true;
            handlesDirty = true;
            return;
        }

        RefreshNamedHandles();
        StartBuildIfNeeded();
    }

    private IFontHandle? GetOrCreateFont(int sizePx, bool preferMediumFallback)
    {
        if (disposed || isolatedAtlas is not { } atlas)
        {
            return null;
        }

        var useMediumFallback = preferMediumFallback
            && currentSignature.Source is OverlayFontSource.SystemFont or OverlayFontSource.CustomFile;
        var assetWeightBucket = currentSignature.Source == OverlayFontSource.NotoSansCjkRegular && currentSignature.FontWeight < 0.62f ? 0 : 1;
        var key = (sizePx, useMediumFallback, assetWeightBucket);
        if (fontCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (resetRequested)
        {
            return null;
        }

        var handle = CreateTextHandle(atlas, currentSignature, sizePx, useMediumFallback);
        fontCache.Add(key, handle);
        buildRequested = true;
        return handle;
    }

    private static IFontHandle CreateTextHandle(
        IFontAtlas atlas,
        FontSignature signature,
        float sizePx,
        bool preferMediumFallback)
    {
        if (signature.Source == OverlayFontSource.GameAxis)
        {
            return atlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, sizePx));
        }

        var fontPath = signature.ResolvedFilePath;
        var primaryAsset = signature.Source == OverlayFontSource.NotoSansCjkRegular
            && signature.FontWeight < 0.62f
            ? DalamudAsset.NotoSansCjkRegular
            : DalamudAsset.NotoSansCjkMedium;
        var fallbackAsset = preferMediumFallback
            ? DalamudAsset.NotoSansCjkMedium
            : DalamudAsset.NotoSansCjkRegular;

        return atlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var cfg = new SafeFontConfig
            {
                SizePx = sizePx,
                PixelSnapH = true,
                OversampleH = 1,
                OversampleV = 1,
                GlyphRanges = MusicGlyphRanges,
            };

            if ((signature.Source is OverlayFontSource.SystemFont or OverlayFontSource.CustomFile)
                && IsValidFontFile(fontPath))
            {
                try
                {
                    var mainFont = tk.AddFontFromFile(fontPath, cfg);

                    // Merge Dalamud's built-in Noto Sans CJK as fallback so Japanese,
                    // Korean, Traditional Chinese, and symbols never show missing boxes.
                    var mergeCfg = new SafeFontConfig
                    {
                        SizePx = sizePx,
                        PixelSnapH = true,
                        OversampleH = 1,
                        OversampleV = 1,
                        FontNo = 2, // Simplified Chinese face in TTC
                        GlyphRanges = MusicGlyphRanges,
                        MergeFont = mainFont,
                    };
                    tk.AddDalamudAssetFont(fallbackAsset, mergeCfg);
                    tk.SetFontScaleMode(mainFont, FontScaleMode.UndoGlobalScale);
                    tk.Font = mainFont;
                    return;
                }
                catch
                {
                    // Fall through cleanly to built-in NotoSansCjk if custom font file is corrupt.
                }
            }

            cfg.FontNo = 2; // Simplified Chinese face in NotoSansCjk TTC
            var assetFont = tk.AddDalamudAssetFont(primaryAsset, cfg);
            tk.SetFontScaleMode(assetFont, FontScaleMode.UndoGlobalScale);
            tk.Font = assetFont;
        }));
    }

    private void StartBuildIfNeeded()
    {
        if (disposed || buildInProgress || !buildRequested || resetRequested || isolatedAtlas is null)
        {
            return;
        }

        buildRequested = false;
        buildInProgress = true;
        activeBuildTask = BuildAtlasAsync(isolatedAtlas);
    }

    private async Task BuildAtlasAsync(IFontAtlas atlas)
    {
        try
        {
            await atlas.BuildFontsAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            buildError = exception;
        }
        finally
        {
            buildInProgress = false;
        }
    }

    private void ResetAtlasOnUiThread()
    {
        resetRequested = false;
        QueueCurrentAtlasForDeferredDisposal();
        if (disposed)
        {
            return;
        }

        AtlasVersion++;
        isolatedAtlas = CreateIsolatedAtlas();
        buildRequested = true;
        buildError = null;
    }

    private void QueueCurrentAtlasForDeferredDisposal()
    {
        var handles = fontCache.Count > 0 ? fontCache.Values.ToArray() : Array.Empty<IFontHandle>();
        fontCache.Clear();
        ClearNamedHandles();

        var atlas = isolatedAtlas;
        isolatedAtlas = null;
        if (atlas is not null)
        {
            atlas.RebuildRecommend -= OnAtlasRebuildRecommended;
            deferredAtlasDisposals.Add((atlas, handles, frameCounter + AtlasDisposeDelayFrames));
        }
        else if (handles.Length > 0)
        {
            foreach (var handle in handles)
            {
                try
                {
                    handle.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private void DrainDeferredAtlasDisposals(bool forceAll)
    {
        for (var i = deferredAtlasDisposals.Count - 1; i >= 0; i--)
        {
            var entry = deferredAtlasDisposals[i];
            if (!forceAll && frameCounter < entry.DisposeAfterFrame)
            {
                continue;
            }

            deferredAtlasDisposals.RemoveAt(i);
            foreach (var handle in entry.Handles)
            {
                try
                {
                    handle.Dispose();
                }
                catch
                {
                }
            }

            try
            {
                entry.Atlas.Dispose();
            }
            catch
            {
            }
        }
    }

    private void ClearNamedHandles()
    {
        primaryFont = null;
        titleFont = null;
        bodyFont = null;
        smallFont = null;
        playlistHeaderFont = null;
        playlistTitleFont = null;
        playlistSubFont = null;
    }

    private void DisposeAtlasOnUiThread()
    {
        foreach (var handle in fontCache.Values)
        {
            handle.Dispose();
        }

        fontCache.Clear();
        ClearNamedHandles();
        if (isolatedAtlas is not null)
        {
            isolatedAtlas.RebuildRecommend -= OnAtlasRebuildRecommended;
            isolatedAtlas.Dispose();
            isolatedAtlas = null;
        }
    }

    private void RefreshNamedHandles()
    {
        if (disposed || !selectionInitialized)
        {
            return;
        }

        primaryFont = GetOrCreateFont(primarySizePx, preferMediumFallback: true);
        titleFont = GetOrCreateFont(titleSizePx, preferMediumFallback: true);
        bodyFont = GetOrCreateFont(bodySizePx, preferMediumFallback: false);
        smallFont = GetOrCreateFont(smallSizePx, preferMediumFallback: false);
        playlistHeaderFont = GetOrCreateFont(playlistHeaderSizePx, preferMediumFallback: true);
        playlistTitleFont = GetOrCreateFont(playlistTitleSizePx, preferMediumFallback: true);
        playlistSubFont = GetOrCreateFont(playlistSubSizePx, preferMediumFallback: false);
    }

    private void UpdateStatus()
    {
        var loadEx = buildError
            ?? primaryFont?.LoadException
            ?? titleFont?.LoadException
            ?? bodyFont?.LoadException
            ?? smallFont?.LoadException
            ?? playlistHeaderFont?.LoadException
            ?? playlistTitleFont?.LoadException
            ?? playlistSubFont?.LoadException;
        if (loadEx is { } ex)
        {
            StatusMessage = "字体加载失败：" + ex.Message;
            statusSettled = !buildInProgress && !buildRequested && !resetRequested;
        }
        else if (IsReady)
        {
            StatusMessage = currentSignature.Source switch
            {
                OverlayFontSource.SystemFont when string.IsNullOrEmpty(currentSignature.ResolvedFilePath)
                    => "未找到所选系统字体，已自动回退到思源黑体",
                OverlayFontSource.CustomFile when string.IsNullOrEmpty(currentSignature.ResolvedFilePath)
                    => "自定义字体路径无效，已自动回退到思源黑体",
                _ => "文字渲染已完成",
            };
            statusSettled = !buildInProgress && !buildRequested && !resetRequested;
        }
        else
        {
            StatusMessage = "正在渲染文字…";
            statusSettled = false;
        }
    }

    private static ushort[] BuildMusicGlyphRanges()
    {
        return new FluentGlyphRangeBuilder()
            .With(
                UnicodeRanges.BasicLatin,
                UnicodeRanges.Latin1Supplement,
                UnicodeRanges.GeneralPunctuation,
                UnicodeRanges.CjkSymbolsandPunctuation,
                // Include the complete common CJK block instead of relying
                // only on the language presets, which omit some characters
                // that occur in modern song lyrics.
                UnicodeRanges.CjkUnifiedIdeographs,
                UnicodeRanges.Hiragana,
                UnicodeRanges.Katakana,
                UnicodeRanges.HalfwidthandFullwidthForms)
            .WithLanguage("zh-CN")
            .WithLanguage("zh-TW")
            .WithLanguage("ja-JP")
            .WithLanguage("ko-KR")
            .With("♪♫•·…—–「」『』【】（）《》〈〉、，。！？：；“”‘’～★☆♥♡→←↑↓×÷±°")
            .Build();
    }

    private readonly record struct FontSignature(
        OverlayFontSource Source,
        string ResolvedFilePath,
        float PrimarySizePx,
        float SecondarySizePx,
        float PlaylistSizePx,
        float UiScale,
        float FontWeight)
    {
        public static FontSignature FromConfig(Configuration config)
        {
            var normalizedCustom = NormalizeFontPath(config.CustomFontPath);
            var resolved = config.FontSource switch
            {
                OverlayFontSource.SystemFont => SystemFontCatalog.ResolveSystemFontPath(NormalizeFontPath(config.SystemFontFile)) ?? string.Empty,
                OverlayFontSource.CustomFile => IsValidFontFile(normalizedCustom)
                    ? normalizedCustom
                    : string.Empty,
                _ => string.Empty,
            };

            return new FontSignature(
                config.FontSource,
                resolved,
                MathF.Round(config.Display.PrimaryFontSize, 1),
                MathF.Round(config.Display.SecondaryFontSize, 1),
                MathF.Round(config.Display.PlaylistFontSize, 1),
                MathF.Round(config.Display.UiScale, 2),
                MathF.Round(config.Display.FontWeight, 2));
        }
    }
}

using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;

namespace BetterMusicControl.Windows;

/// <summary>
/// 插件独立的字体图集。同一帧请求的字号会合并为一次构建，避免初始化整套
/// OmenTools 服务，也避免每个新字号分别重建一次图集。
/// </summary>
internal sealed class OverlayFontManager : IDisposable
{
    private static readonly string[] ValidFontExtensions = [".ttf", ".otf", ".ttc"];

    private static readonly unsafe ushort[] DefaultFontRange = BuildRange(
        null,
        ImGui.GetIO().Fonts.GetGlyphRangesDefault(),
        ImGui.GetIO().Fonts.GetGlyphRangesChineseFull(),
        ImGui.GetIO().Fonts.GetGlyphRangesKorean());

    private readonly IUiBuilder uiBuilder;
    private readonly Dictionary<float, IFontHandle> fonts = [];

    private IFontAtlas? fontAtlas;
    private IFontHandle? primaryFont;
    private IFontHandle? titleFont;
    private IFontHandle? bodyFont;
    private IFontHandle? smallFont;

    private float primarySizePx;
    private float titleSizePx;
    private float bodySizePx;
    private float smallSizePx;
    private string currentFontPath = string.Empty;
    private int currentFontFaceIndex;

    private FontSignature currentSignature;
    private bool selectionInitialized;
    private bool pendingRebuild;
    private double pendingRebuildAt;
    private bool resetRequested;
    private volatile bool buildRequested;
    private volatile bool buildInProgress;
    private Exception? buildError;
    private bool disposed;

    public OverlayFontManager(IUiBuilder uiBuilder)
    {
        this.uiBuilder = uiBuilder;
        fontAtlas = uiBuilder.CreateFontAtlas(FontAtlasAutoRebuildMode.Disable);
    }

    public IFontHandle? PrimaryFont => primaryFont;
    public IFontHandle? TitleFont => titleFont;
    public IFontHandle? BodyFont => bodyFont;
    public IFontHandle? SmallFont => smallFont;

    public bool IsReady =>
        primaryFont?.Available == true
        && titleFont?.Available == true
        && bodyFont?.Available == true
        && smallFont?.Available == true;

    internal bool HasPendingRebuild => pendingRebuild;

    public string StatusMessage { get; private set; } = "初始化中…";

    /// <summary>
    /// 按整数像素字号获取字体；缺失字号会在下一帧与其他字号合并构建。
    /// </summary>
    internal IFontHandle? GetCachedFont(float sizePx)
    {
        if (disposed)
        {
            return null;
        }

        var roundedSize = Math.Clamp(MathF.Round(sizePx), 1f, 256f);
        return GetOrCreateFont(roundedSize);
    }

    /// <summary>
    /// 提前登记一组整数像素字号，统一在下一帧构建。
    /// </summary>
    internal void PrewarmFonts(IEnumerable<float> sizes)
    {
        if (disposed)
        {
            return;
        }

        var roundedSizes = sizes
            .Select(size => Math.Clamp(MathF.Round(size), 1f, 256f))
            .Distinct();
        foreach (var size in roundedSizes)
        {
            GetOrCreateFont(size);
        }
    }

    public void EnsureBuilt(Configuration config)
    {
        var signature = FontSignature.FromConfig(config);
        if (!selectionInitialized || !signature.Equals(currentSignature))
        {
            ApplySignature(signature);
            return;
        }

        pendingRebuild = false;
        RefreshHandles();
        UpdateStatus();
    }

    public void RequestRebuildDebounced(Configuration config, double nowSeconds, double delaySeconds = 0.25)
    {
        var signature = FontSignature.FromConfig(config);
        if (signature.Equals(currentSignature))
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

        if (pendingRebuild && nowSeconds >= pendingRebuildAt)
        {
            pendingRebuild = false;
            ApplySignature(FontSignature.FromConfig(config));
        }

        if (resetRequested && !buildInProgress)
        {
            ResetAtlas();
            RefreshHandles();
        }

        StartBuild();
        RefreshHandles();
        UpdateStatus();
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
        primaryFont = null;
        titleFont = null;
        bodyFont = null;
        smallFont = null;

        if (!buildInProgress)
        {
            DisposeAtlas();
        }
    }

    private void ApplySignature(FontSignature signature)
    {
        if (disposed)
        {
            return;
        }

        var hadSelection = selectionInitialized;
        var desiredPath = signature.ResolvedFilePath;
        var fontChanged = !string.Equals(currentFontPath, desiredPath, StringComparison.OrdinalIgnoreCase)
            || currentFontFaceIndex != 0;

        currentSignature = signature;
        currentFontPath = desiredPath;
        currentFontFaceIndex = 0;
        selectionInitialized = true;
        pendingRebuild = false;
        buildError = null;
        StatusMessage = "正在渲染文字…";

        var scale = signature.UiScale;
        primarySizePx = MathF.Round(signature.PrimarySizePx * scale);
        titleSizePx = MathF.Round(Math.Clamp(signature.PrimarySizePx, 12f, 32f) * scale);
        bodySizePx = MathF.Round(signature.SecondarySizePx * scale);
        smallSizePx = MathF.Round(Math.Clamp(signature.SecondarySizePx, 10f, 20f) * scale);

        // 初次创建的空图集无需清除；只有真正切换字体时才丢弃旧字体。
        if (fontChanged && hadSelection)
        {
            resetRequested = true;
            buildRequested = true;
            if (!buildInProgress)
            {
                ResetAtlas();
            }
        }

        RefreshHandles();
    }

    private IFontHandle? GetOrCreateFont(float sizePx)
    {
        if (disposed || fontAtlas is not { } atlas)
        {
            return null;
        }

        if (fonts.TryGetValue(sizePx, out var cached))
        {
            return cached;
        }

        var fontPath = currentFontPath;
        var fontFaceIndex = currentFontFaceIndex;
        var iconFontHandle = atlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk =>
            {
                tk.Font = tk.AddFontAwesomeIconFont(new()
                {
                    SizePx = sizePx,
                    PixelSnapH = true,
                });
            });
        });

        var handle = atlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk =>
            {
                var font = File.Exists(fontPath)
                    ? tk.AddFontFromFile(fontPath, new()
                    {
                        SizePx = sizePx,
                        PixelSnapH = true,
                        GlyphRanges = DefaultFontRange,
                        FontNo = fontFaceIndex,
                    })
                    : tk.AddDalamudDefaultFont(sizePx, DefaultFontRange);

                tk.AddGameSymbol(new()
                {
                    SizePx = sizePx,
                    PixelSnapH = true,
                    MergeFont = font,
                });
                tk.Font = font;
            });

            e.OnPostBuild(tk =>
            {
                var iconFont = tk.GetFont(iconFontHandle);
                tk.FitRatio(iconFont);
                iconFont.Ascent = tk.Font.Ascent;
                tk.CopyGlyphsAcrossFonts(
                    iconFont,
                    tk.Font,
                    false,
                    rangeLow: '\ue000',
                    rangeHigh: '\uf8ff');
            });
        });

        fonts.Add(sizePx, handle);
        buildRequested = true;
        return handle;
    }

    private void StartBuild()
    {
        if (disposed || buildInProgress || !buildRequested || resetRequested || fontAtlas is null)
        {
            return;
        }

        buildRequested = false;
        buildInProgress = true;
        _ = BuildAtlasAsync();
    }

    private async Task BuildAtlasAsync()
    {
        try
        {
            if (fontAtlas is { } atlas)
            {
                await atlas.BuildFontsAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            buildError = exception;
        }
        finally
        {
            buildInProgress = false;
            if (disposed)
            {
                DisposeAtlas();
            }
        }
    }

    private void ResetAtlas()
    {
        resetRequested = false;
        DisposeAtlas();
        if (disposed)
        {
            return;
        }

        fontAtlas = uiBuilder.CreateFontAtlas(FontAtlasAutoRebuildMode.Disable);
        buildRequested = true;
        buildError = null;
    }

    private void DisposeAtlas()
    {
        fonts.Clear();
        primaryFont = null;
        titleFont = null;
        bodyFont = null;
        smallFont = null;
        fontAtlas?.Dispose();
        fontAtlas = null;
    }

    private void RefreshHandles()
    {
        if (disposed || !selectionInitialized)
        {
            return;
        }

        primaryFont = GetOrCreateFont(primarySizePx);
        titleFont = GetOrCreateFont(titleSizePx);
        bodyFont = GetOrCreateFont(bodySizePx);
        smallFont = GetOrCreateFont(smallSizePx);
    }

    private void UpdateStatus()
    {
        if (disposed)
        {
            return;
        }

        if (buildError is { } error)
        {
            StatusMessage = "字体加载失败：" + error.Message;
            return;
        }

        var loadException = primaryFont?.LoadException
            ?? titleFont?.LoadException
            ?? bodyFont?.LoadException
            ?? smallFont?.LoadException;
        if (loadException is { } exception)
        {
            StatusMessage = "字体加载失败：" + exception.Message;
            return;
        }

        if (buildInProgress || buildRequested || resetRequested)
        {
            StatusMessage = "正在渲染文字…";
            return;
        }

        StatusMessage = currentSignature.Source switch
        {
            OverlayFontSource.SystemFont when string.IsNullOrEmpty(currentSignature.ResolvedFilePath)
                => "未找到所选系统字体，已自动回退到卫月默认字体",
            OverlayFontSource.CustomFile when string.IsNullOrEmpty(currentSignature.ResolvedFilePath)
                => "自定义字体路径无效，已自动回退到卫月默认字体",
            _ => "文字渲染已完成",
        };
    }

    public static bool IsValidFontFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        var ext = Path.GetExtension(trimmed);
        return ValidFontExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) && File.Exists(trimmed);
    }

    private static unsafe ushort[] BuildRange(ushort[]? extraRanges, params ushort*[] nativeRanges)
    {
        var builder = new ImFontGlyphRangesBuilderPtr(ImGuiNative.ImFontGlyphRangesBuilder());
        try
        {
            foreach (var range in nativeRanges)
            {
                builder.AddRanges(range);
            }

            if (extraRanges is { Length: > 0 })
            {
                fixed (ushort* p = extraRanges)
                {
                    builder.AddRanges(p);
                }
            }

            builder.AddText("↔←→↑↓《》■※☀★☆♥♡℃℉°♪✓√◎◆◇●△▽▼▲≤≥≈");
            return builder.BuildRangesToArray();
        }
        finally
        {
            builder.Destroy();
        }
    }

    private readonly record struct FontSignature(
        OverlayFontSource Source,
        string ResolvedFilePath,
        float PrimarySizePx,
        float SecondarySizePx,
        float UiScale)
    {
        public static FontSignature FromConfig(Configuration config)
        {
            var resolved = config.FontSource switch
            {
                OverlayFontSource.SystemFont => SystemFontCatalog.ResolveSystemFontPath(config.SystemFontFile) ?? string.Empty,
                OverlayFontSource.CustomFile => IsValidFontFile(config.CustomFontPath)
                    ? config.CustomFontPath.Trim()
                    : string.Empty,
                _ => string.Empty,
            };

            return new FontSignature(
                config.FontSource,
                resolved,
                MathF.Round(config.PrimaryFontSize, 1),
                MathF.Round(config.SecondaryFontSize, 1),
                MathF.Round(config.UiScale, 2));
        }
    }
}

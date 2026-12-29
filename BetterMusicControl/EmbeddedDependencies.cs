using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterMusicControl;

/// <summary>
/// Resolves WinRT runtime assemblies into the Default ALC once per process so
/// plugin reloads never collide with CsWinRT's global registration.
///
/// Expected byte sizes and SHA-256 digests are pinned inside this assembly as
/// the sole trust anchor. Missing runtimes are downloaded off the game thread
/// using multi-source failover (primary domestic bucket with pre-download hash
/// verification -> domestic GitHub mirrors -> direct GitHub Release bundle).
/// </summary>
internal static class EmbeddedDependencies
{
    private const string ResourcePrefix = "BetterMusicControl.Embedded.";

    private const string PrimaryManifestUrl = "https://bmc.cn-nb2.rains3.com/dependencies.json";
    private const string GitHubReleasePageUrl = "https://github.com/XiaoziTAT/BetterMusicControl/releases/tag/deps-winrt";
    private const string GitHubDirectBundleUrl = "https://github.com/XiaoziTAT/BetterMusicControl/releases/download/deps-winrt/winrt-deps.zip";
    private static readonly string[] FallbackBundleUrls =
    [
        "https://gh-proxy.com/" + GitHubDirectBundleUrl,
        "https://ghfast.top/" + GitHubDirectBundleUrl,
        GitHubDirectBundleUrl,
    ];

    private const int MaxManifestBytes = 256 * 1024;
    private const long MaxDependencyBytes = 64L * 1024 * 1024;
    private const long MaxBundleBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(15);

    internal static readonly DependencySpec WinRtRuntimeSpec = DependencySpec.Create(
        "WinRT.Runtime",
        528_944L,
        "bcf3a14e8712a90837fc5c0d8c8a24696af2bd7f74e9767597ec81ededfb23db");

    internal static readonly DependencySpec WindowsSdkNetSpec = DependencySpec.Create(
        "Microsoft.Windows.SDK.NET",
        24_877_600L,
        "0ec371d93798852e36461c8adddbeadce0f963a04752f0b64e54fe19c1c834a7");

    private static readonly DependencySpec[] RequiredSpecs = [WinRtRuntimeSpec, WindowsSdkNetSpec];

    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static string? pluginDirectory;
    private static string? dependencyDirectory;
    private static AssemblyLoadContext? registeredContext;
    private static Func<AssemblyLoadContext, AssemblyName, Assembly?>? registeredHandler;
    private static readonly object StatusGate = new();
    private static string lastActionSummary = "尚未检查运行库状态";
    private static int dependencyOpInProgress;
    private static readonly Dictionary<string, (string Path, long Length, long LastWriteUtcTicks)> VerifiedFileCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal sealed record DependencyFileStatus(
        string SimpleName,
        string FileName,
        long ExpectedBytes,
        string ExpectedSha256Hex,
        bool LoadedInMemory,
        bool VerifiedOnDisk,
        string? VerifiedPath,
        string SourceLabel);

    internal sealed record DependencySourceProbeResult(
        string Name,
        string Url,
        bool Reachable,
        int? HttpStatusCode,
        long LatencyMs,
        bool? HashMatched,
        string Detail);

    internal sealed record DependencyRuntimeReport(
        string CacheDirectory,
        DependencyFileStatus WinRtRuntime,
        DependencyFileStatus WindowsSdkNet,
        string LastActionSummary,
        bool OperationInProgress);

    internal static bool IsOperationInProgress => Volatile.Read(ref dependencyOpInProgress) != 0;

    [ModuleInitializer]
    internal static void Initialize()
    {
        EnsureResolverRegistered();
    }

    internal static void EnsureResolverRegistered()
    {
        lock (StatusGate)
        {
            if (registeredHandler is not null)
            {
                return;
            }

            var assembly = typeof(EmbeddedDependencies).Assembly;
            var context = AssemblyLoadContext.GetLoadContext(assembly) ?? AssemblyLoadContext.Default;
            Func<AssemblyLoadContext, AssemblyName, Assembly?> handler = static (_, name) => Resolve(name);
            context.Resolving += handler;
            registeredContext = context;
            registeredHandler = handler;
        }
    }

    internal static void UnregisterResolver()
    {
        lock (StatusGate)
        {
            if (registeredContext is not null && registeredHandler is not null)
            {
                registeredContext.Resolving -= registeredHandler;
            }

            registeredContext = null;
            registeredHandler = null;
        }
    }

    internal static void SetPluginDirectory(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Volatile.Write(ref pluginDirectory, directory);
        }
    }

    internal static void SetDirectories(string? pluginDir, string? cacheDir)
    {
        SetPluginDirectory(pluginDir);
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            Volatile.Write(ref dependencyDirectory, cacheDir);
        }
    }

    internal static async Task EnsureDependenciesAsync(
        string? fallbackDirectory,
        Action? onDownloadStarted = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null,
        CancellationToken cancellationToken = default,
        bool ensureDiskCache = false)
    {
        Interlocked.Increment(ref dependencyOpInProgress);
        try
        {
            await EnsureDependenciesCoreAsync(
                fallbackDirectory,
                onDownloadStarted,
                logInfo,
                logWarn,
                cancellationToken,
                ensureDiskCache).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref dependencyOpInProgress);
        }
    }

    private static async Task EnsureDependenciesCoreAsync(
        string? fallbackDirectory,
        Action? onDownloadStarted,
        Action<string>? logInfo,
        Action<string>? logWarn,
        CancellationToken cancellationToken,
        bool ensureDiskCache)
    {
        var missing = GetMissingSpecs(fallbackDirectory, requireDiskCopy: ensureDiskCache);
        if (missing.Length == 0)
        {
            SetLastActionSummary("本地运行库校验通过（无需下载）");
            return;
        }

        var cacheDirectory = Volatile.Read(ref dependencyDirectory)
            ?? throw new InvalidOperationException("运行库缓存目录尚未初始化。");
        Directory.CreateDirectory(cacheDirectory);

        await using var lockHandle = await AcquireDownloadLockAsync(cacheDirectory, cancellationToken)
            .ConfigureAwait(false);

        SweepStaleTempFiles(cacheDirectory);

        // Re-check after acquiring the cross-process lock in case another game
        // instance just finished downloading and verifying the files.
        missing = GetMissingSpecs(fallbackDirectory, requireDiskCopy: ensureDiskCache);
        if (missing.Length == 0)
        {
            SetLastActionSummary("本地运行库校验通过（已由并发实例就绪）");
            return;
        }

        onDownloadStarted?.Invoke();
        SetLastActionSummary("正在从云端下载并校验 WinRT 运行库…");
        var errors = new List<string>();

        // Source 1: Primary domestic bucket (manifest pre-check against pinned SHA-256).
        try
        {
            await TryDownloadFromPrimaryManifestAsync(
                new Uri(PrimaryManifestUrl, UriKind.Absolute),
                missing,
                cacheDirectory,
                logInfo,
                logWarn,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetLastActionSummary("下载已取消");
            throw;
        }
        catch (Exception ex)
        {
            var reason = $"主下载源不可用: {FormatProbeError(ex)}";
            errors.Add(reason);
            logWarn?.Invoke($"[WinRT运行库] {reason}，正在切换备用源…");
        }

        missing = GetMissingSpecs(fallbackDirectory, requireDiskCopy: ensureDiskCache);
        if (missing.Length == 0)
        {
            SetLastActionSummary("已通过主下载源（rains3）下载并完成 SHA-256 校验");
            return;
        }

        // Source 2 & 3: Domestic GitHub mirrors -> Direct GitHub Release compressed bundle.
        foreach (var bundleUrl in FallbackBundleUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var host = new Uri(bundleUrl).Host;
            try
            {
                logInfo?.Invoke($"[WinRT运行库] 尝试从备用源下载压缩包: {bundleUrl}");
                SetLastActionSummary($"主源不可用，正在从备用源（{host}）下载…");
                await TryDownloadFromZipBundleAsync(
                    new Uri(bundleUrl, UriKind.Absolute),
                    missing,
                    cacheDirectory,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                SetLastActionSummary("下载已取消");
                throw;
            }
            catch (Exception ex)
            {
                var reason = $"备用源失败 ({host}): {FormatProbeError(ex)}";
                errors.Add(reason);
                logWarn?.Invoke($"[WinRT运行库] {reason}");
            }

            missing = GetMissingSpecs(fallbackDirectory, requireDiskCopy: ensureDiskCache);
            if (missing.Length == 0)
            {
                SetLastActionSummary($"已通过备用下载源（{host}）下载并完成 SHA-256 校验");
                return;
            }
        }

        var missingNames = string.Join("、", missing.Select(spec => spec.FileName));
        var detail = errors.Count > 0 ? "（" + string.Join("；", errors) + "）" : string.Empty;
        SetLastActionSummary($"下载或校验失败：{missingNames}");
        throw new InvalidOperationException(
            $"WinRT 运行库（{missingNames}）下载或 SHA-256 校验失败{detail}。"
            + $"请检查网络后重载插件，或从 {GitHubReleasePageUrl} 手动下载 winrt-deps.zip 解压至：{cacheDirectory}");
    }

    /// <summary>
    /// Preloads both WinRT assemblies into AssemblyLoadContext.Default off the
    /// game thread so the Framework thread never stalls reading or parsing 25 MB
    /// of WinRT metadata when BackendClient initializes.
    /// </summary>
    internal static void PreloadSharedAssemblies(string? fallbackDirectory)
    {
        GetShared(WinRtRuntimeSpec.SimpleName, fallbackDirectory);
        GetShared(WindowsSdkNetSpec.SimpleName, fallbackDirectory);
    }

    internal static DependencyRuntimeReport GetRuntimeReport(string? fallbackDirectory, bool forceDiskRehash = false)
    {
        if (forceDiskRehash)
        {
            lock (StatusGate)
            {
                VerifiedFileCache.Clear();
            }
        }

        var cacheDir = Volatile.Read(ref dependencyDirectory) ?? string.Empty;
        var winRt = InspectDependencyStatus(WinRtRuntimeSpec, fallbackDirectory);
        var sdkNet = InspectDependencyStatus(WindowsSdkNetSpec, fallbackDirectory);
        string summary;
        lock (StatusGate)
        {
            summary = lastActionSummary;
        }

        return new DependencyRuntimeReport(
            cacheDir,
            winRt,
            sdkNet,
            summary,
            IsOperationInProgress);
    }

    internal static async Task<IReadOnlyList<DependencySourceProbeResult>> ProbeDownloadSourcesAsync(
        CancellationToken cancellationToken = default)
    {
        var probeTimeout = TimeSpan.FromSeconds(6);
        var tasks = new List<Task<DependencySourceProbeResult>>(1 + FallbackBundleUrls.Length)
        {
            ProbePrimaryManifestSourceAsync(probeTimeout, cancellationToken),
        };

        for (var i = 0; i < FallbackBundleUrls.Length; i++)
        {
            var url = FallbackBundleUrls[i];
            var label = i switch
            {
                0 => "备用源 1（gh-proxy.com 国内镜像）",
                1 => "备用源 2（ghfast.top 国内镜像）",
                _ => "备用源 3（GitHub 官方直连）",
            };
            tasks.Add(ProbeBundleSourceAsync(label, url, probeTimeout, cancellationToken));
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task<DependencySourceProbeResult> ProbePrimaryManifestSourceAsync(
        TimeSpan timeout,
        CancellationToken callerToken)
    {
        const string name = "主下载源（rains3 国内对象存储）";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            cts.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, PrimaryManifestUrl);
            using var response = await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                sw.Stop();
                return new DependencySourceProbeResult(name, PrimaryManifestUrl, false, code, sw.ElapsedMilliseconds, null, $"HTTP {code}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            await CopyWithStallTimeoutAndHashAsync(stream, memory, null, MaxManifestBytes, cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(memory.ToArray());
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
            {
                sw.Stop();
                return new DependencySourceProbeResult(name, PrimaryManifestUrl, false, code, sw.ElapsedMilliseconds, false, "清单格式异常（缺少 files）");
            }

            var allMatch = true;
            foreach (var spec in RequiredSpecs)
            {
                if (!files.TryGetProperty(spec.FileName, out var entry)
                    || entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("sha256", out var shaProp)
                    || shaProp.ValueKind != JsonValueKind.String
                    || shaProp.GetString() is not { Length: 64 } hex
                    || !hex.All(Uri.IsHexDigit)
                    || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hex), spec.ExpectedSha256Bytes))
                {
                    allMatch = false;
                    break;
                }
            }

            sw.Stop();
            return allMatch
                ? new DependencySourceProbeResult(name, PrimaryManifestUrl, true, code, sw.ElapsedMilliseconds, true, "通畅 · 清单 SHA-256 完全匹配")
                : new DependencySourceProbeResult(name, PrimaryManifestUrl, false, code, sw.ElapsedMilliseconds, false, "连通但清单 SHA-256 不匹配（将自动跳过）");
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            sw.Stop();
            return new DependencySourceProbeResult(name, PrimaryManifestUrl, false, null, sw.ElapsedMilliseconds, null, "连接超时");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DependencySourceProbeResult(name, PrimaryManifestUrl, false, null, sw.ElapsedMilliseconds, null, FormatProbeError(ex));
        }
    }

    private static async Task<DependencySourceProbeResult> ProbeBundleSourceAsync(
        string name,
        string url,
        TimeSpan timeout,
        CancellationToken callerToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            cts.CancelAfter(timeout);

            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResp = await HttpClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var code = (int)headResp.StatusCode;

            // Some proxies disallow HEAD (405) or return misleading headers; fall back to a 1-byte Range GET.
            if (code is 405 or 501)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
                getReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                using var getResp = await HttpClient.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                var getCode = (int)getResp.StatusCode;
                sw.Stop();
                if (getResp.IsSuccessStatusCode && !IsHtmlContentType(getResp))
                {
                    return new DependencySourceProbeResult(name, url, true, getCode, sw.ElapsedMilliseconds, null, "通畅 · 备用压缩包可访问");
                }

                return new DependencySourceProbeResult(
                    name,
                    url,
                    false,
                    getCode,
                    sw.ElapsedMilliseconds,
                    null,
                    IsHtmlContentType(getResp) ? "返回了 HTML 页面而非压缩包" : $"HTTP {getCode}");
            }

            sw.Stop();
            if (headResp.IsSuccessStatusCode && !IsHtmlContentType(headResp))
            {
                var sizeHint = headResp.Content.Headers.ContentLength is { } len and > 0
                    ? $"（{len / (1024.0 * 1024.0):F2} MB）"
                    : string.Empty;
                return new DependencySourceProbeResult(name, url, true, code, sw.ElapsedMilliseconds, null, $"通畅 · 备用压缩包可访问{sizeHint}");
            }

            var errDetail = code == 404
                ? "HTTP 404（尚未在 GitHub 发布 deps-winrt 备用包）"
                : IsHtmlContentType(headResp)
                    ? "返回了 HTML 页面而非压缩包"
                    : $"HTTP {code}";
            return new DependencySourceProbeResult(name, url, false, code, sw.ElapsedMilliseconds, null, errDetail);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            sw.Stop();
            return new DependencySourceProbeResult(name, url, false, null, sw.ElapsedMilliseconds, null, "连接超时");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DependencySourceProbeResult(name, url, false, null, sw.ElapsedMilliseconds, null, FormatProbeError(ex));
        }
    }

    private static string FormatProbeError(Exception ex)
    {
        var text = ex.Message ?? string.Empty;
        if (text.Contains("SSL", StringComparison.OrdinalIgnoreCase)
            || text.Contains("TLS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
        {
            return "HTTPS/TLS 握手失败（当前网络暂不可达）";
        }

        if (text.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Name or service", StringComparison.OrdinalIgnoreCase))
        {
            return "域名解析失败";
        }

        if (text.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reset", StringComparison.OrdinalIgnoreCase))
        {
            return "连接被远端重置";
        }

        return text;
    }

    private static DependencyFileStatus InspectDependencyStatus(DependencySpec spec, string? fallbackDirectory)
    {
        var loaded = FindLoaded(AssemblyLoadContext.Default, spec.SimpleName) is not null;
        var verifiedPath = FindVerifiedLocalDependency(spec, fallbackDirectory);
        var hasEmbedded = typeof(EmbeddedDependencies).Assembly.GetManifestResourceInfo(ResourcePrefix + spec.FileName) is not null;

        string sourceLabel;
        if (verifiedPath is not null)
        {
            var cacheDir = Volatile.Read(ref dependencyDirectory);
            var inCache = !string.IsNullOrWhiteSpace(cacheDir)
                && string.Equals(
                    Path.GetFullPath(Path.GetDirectoryName(verifiedPath) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(cacheDir).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            sourceLabel = inCache ? "配置缓存目录（SHA-256 校验通过）" : "本地插件目录（SHA-256 校验通过）";
        }
        else if (hasEmbedded)
        {
            sourceLabel = "内嵌于插件程序集";
        }
        else if (loaded)
        {
            sourceLabel = "已加载于当前进程内存（本地缓存目录暂无副本）";
        }
        else
        {
            sourceLabel = "未找到有效文件";
        }

        return new DependencyFileStatus(
            spec.SimpleName,
            spec.FileName,
            spec.ExpectedBytes,
            spec.ExpectedSha256Hex,
            loaded,
            verifiedPath is not null,
            verifiedPath,
            sourceLabel);
    }

    private static void SweepStaleTempFiles(string directory)
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(5);
            foreach (var tmp in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                try
                {
                    var info = new FileInfo(tmp);
                    if (info.Exists && info.LastWriteTimeUtc < cutoff)
                    {
                        info.Delete();
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static void SetLastActionSummary(string text)
    {
        lock (StatusGate)
        {
            lastActionSummary = text;
        }
    }

    internal static async Task TryDownloadFromPrimaryManifestAsync(
        Uri manifestUri,
        DependencySpec[] missing,
        string cacheDirectory,
        Action<string>? logInfo,
        Action<string>? logWarn,
        CancellationToken cancellationToken)
    {
        var manifestBytes = await DownloadBytesLimitedAsync(manifestUri, MaxManifestBytes, cancellationToken)
            .ConfigureAwait(false);
        using var manifest = JsonDocument.Parse(manifestBytes);
        if (!manifest.RootElement.TryGetProperty("files", out var files)
            || files.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("云端清单缺少 files 字段。");
        }

        var targets = new List<(DependencySpec Spec, Uri Url)>(missing.Length);
        foreach (var spec in missing)
        {
            if (!files.TryGetProperty(spec.FileName, out var entry)
                || entry.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"云端清单缺少 {spec.FileName}。");
            }

            var url = entry.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
            var manifestHex = entry.TryGetProperty("sha256", out var shaProp) ? shaProp.GetString() : null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && manifestUri.IsLoopback))
                || !string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new InvalidDataException($"{spec.FileName} 的下载地址不是有效的 HTTPS 地址。");
            }

            if (manifestHex is null
                || manifestHex.Length != 64
                || !manifestHex.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException($"{spec.FileName} 的清单 SHA-256 格式无效。");
            }

            // Pre-download trust check: compare the remote manifest's SHA-256
            // against our compiled-in digest BEFORE downloading the DLL bytes.
            var manifestHash = Convert.FromHexString(manifestHex);
            if (!CryptographicOperations.FixedTimeEquals(manifestHash, spec.ExpectedSha256Bytes))
            {
                logWarn?.Invoke(
                    $"[WinRT运行库] 主源清单 {spec.FileName} 哈希与插件内置校验值不匹配，已跳过该源。");
                throw new InvalidDataException($"{spec.FileName} 云端清单哈希与插件预期版本不符。");
            }

            targets.Add((spec, uri));
        }

        foreach (var (spec, uri) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logInfo?.Invoke($"[WinRT运行库] 正在从主下载源获取 {spec.FileName}…");
            await DownloadSingleDependencyAsync(
                uri,
                spec,
                Path.Combine(cacheDirectory, spec.FileName),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DownloadSingleDependencyAsync(
        Uri uri,
        DependencySpec spec,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await SendHeadersAsync(uri, cancellationToken).ConfigureAwait(false);
            if (IsHtmlContentType(response))
            {
                throw new InvalidDataException($"{spec.FileName} 下载源返回了 HTML 页面而非二进制文件。");
            }

            if (response.Content.Headers.ContentLength is { } advertised
                && (advertised > MaxDependencyBytes || advertised != spec.ExpectedBytes))
            {
                throw new InvalidDataException(
                    $"{spec.FileName} 响应大小异常（预期 {spec.ExpectedBytes} B，实际 {advertised} B）。");
            }

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var totalBytes = await CopyWithStallTimeoutAndHashAsync(
                    source,
                    destination,
                    hash,
                    Math.Min(MaxDependencyBytes, spec.ExpectedBytes),
                    cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

                if (totalBytes != spec.ExpectedBytes)
                {
                    throw new InvalidDataException(
                        $"{spec.FileName} 文件大小校验失败（预期 {spec.ExpectedBytes} B，实际 {totalBytes} B）。");
                }

                var actualHash = hash.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(actualHash, spec.ExpectedSha256Bytes))
                {
                    throw new InvalidDataException($"{spec.FileName} 的 SHA-256 校验失败。");
                }
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    internal static async Task TryDownloadFromZipBundleAsync(
        Uri bundleUri,
        DependencySpec[] missing,
        string cacheDirectory,
        CancellationToken cancellationToken)
    {
        var tempZipPath = Path.Combine(cacheDirectory, "winrt-deps." + Guid.NewGuid().ToString("N") + ".zip.tmp");
        try
        {
            using (var response = await SendHeadersAsync(bundleUri, cancellationToken).ConfigureAwait(false))
            {
                if (IsHtmlContentType(response))
                {
                    throw new InvalidDataException("镜像站返回了 HTML 页面而非压缩包。");
                }

                if (response.Content.Headers.ContentLength is > MaxBundleBytes)
                {
                    throw new InvalidDataException("依赖压缩包超过 32 MiB 大小限制。");
                }

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var destination = new FileStream(
                    tempZipPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var zipBytes = await CopyWithStallTimeoutAndHashAsync(
                    source,
                    destination,
                    hash: null,
                    MaxBundleBytes,
                    cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (zipBytes < 64)
                {
                    throw new InvalidDataException("依赖压缩包内容为空或格式无效。");
                }
            }

            using var archive = ZipFile.OpenRead(tempZipPath);
            foreach (var spec in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), spec.FileName, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    throw new InvalidDataException($"压缩包内缺少 {spec.FileName}。");
                }

                if (entry.Length != spec.ExpectedBytes)
                {
                    throw new InvalidDataException(
                        $"压缩包内 {spec.FileName} 大小不匹配（预期 {spec.ExpectedBytes} B，实际 {entry.Length} B）。");
                }

                var targetPath = Path.Combine(cacheDirectory, spec.FileName);
                var tempDllPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (var entryStream = entry.Open())
                    await using (var outStream = new FileStream(
                        tempDllPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[81920];
                        long total = 0;
                        while (true)
                        {
                            var read = await entryStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            total += read;
                            if (total > spec.ExpectedBytes)
                            {
                                throw new InvalidDataException($"{spec.FileName} 解压大小超出预期。");
                            }

                            hash.AppendData(buffer, 0, read);
                            await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        }

                        await outStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        if (total != spec.ExpectedBytes)
                        {
                            throw new InvalidDataException($"{spec.FileName} 解压不完整。");
                        }

                        var actualHash = hash.GetHashAndReset();
                        if (!CryptographicOperations.FixedTimeEquals(actualHash, spec.ExpectedSha256Bytes))
                        {
                            throw new InvalidDataException($"{spec.FileName} 解压后 SHA-256 校验失败。");
                        }
                    }

                    File.Move(tempDllPath, targetPath, overwrite: true);
                }
                finally
                {
                    TryDeleteFile(tempDllPath);
                }
            }
        }
        finally
        {
            TryDeleteFile(tempZipPath);
        }
    }

    private static async Task<HttpResponseMessage> SendHeadersAsync(Uri uri, CancellationToken callerToken)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        headerCts.CancelAfter(HeaderTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        HttpResponseMessage response;
        try
        {
            response = await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                headerCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException($"连接超时（超过 {HeaderTimeout.TotalSeconds:F0} 秒未响应）。");
        }

        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"HTTP {code}");
        }

        return response;
    }

    private static async Task<byte[]> DownloadBytesLimitedAsync(
        Uri uri,
        int maxBytes,
        CancellationToken callerToken)
    {
        using var response = await SendHeadersAsync(uri, callerToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is > 0 && response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidDataException("响应内容超过大小限制。");
        }

        await using var source = await response.Content.ReadAsStreamAsync(callerToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await CopyWithStallTimeoutAndHashAsync(source, memory, hash: null, maxBytes, callerToken)
            .ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task<long> CopyWithStallTimeoutAndHashAsync(
        Stream source,
        Stream destination,
        IncrementalHash? hash,
        long maxBytes,
        CancellationToken callerToken)
    {
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            stallCts.CancelAfter(StallTimeout);
            int read;
            try
            {
                read = await source.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
            {
                throw new TimeoutException($"下载停滞超过 {StallTimeout.TotalSeconds:F0} 秒。");
            }
            finally
            {
                stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("下载内容超出允许的大小上限。");
            }

            hash?.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), callerToken).ConfigureAwait(false);
        }

        return total;
    }

    private static async Task<FileStream> AcquireDownloadLockAsync(
        string cacheDirectory,
        CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(cacheDirectory, ".download.lock");
        var deadline = Environment.TickCount64 + 90_000;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && Environment.TickCount64 < deadline)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static Assembly? Resolve(AssemblyName name)
    {
        var simpleName = name.Name;
        return simpleName is null ? null : GetShared(simpleName);
    }

    internal static Assembly? GetShared(string simpleName, string? fallbackDirectory = null)
    {
        if (simpleName is not ("WinRT.Runtime" or "Microsoft.Windows.SDK.NET"))
        {
            return null;
        }

        lock (typeof(AssemblyLoadContext))
        {
            var winrt = EnsureSharedInDefault(WinRtRuntimeSpec, fallbackDirectory);
            return simpleName == WinRtRuntimeSpec.SimpleName
                ? winrt
                : EnsureSharedInDefault(WindowsSdkNetSpec, fallbackDirectory);
        }
    }

    private static Assembly? EnsureSharedInDefault(DependencySpec spec, string? fallbackDirectory = null)
    {
        var defaultContext = AssemblyLoadContext.Default;
        var existing = FindLoaded(defaultContext, spec.SimpleName);
        if (existing is not null)
        {
            return existing;
        }

        var localPath = FindVerifiedLocalDependency(spec, fallbackDirectory);
        if (localPath is not null)
        {
            using var fileStream = new FileStream(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return defaultContext.LoadFromStream(fileStream);
        }

        using var stream = typeof(EmbeddedDependencies).Assembly
            .GetManifestResourceStream(ResourcePrefix + spec.FileName);
        if (stream is not null)
        {
            return defaultContext.LoadFromStream(stream);
        }

        return null;
    }

    private static bool IsHtmlContentType(HttpResponseMessage response) =>
        string.Equals(
            response.Content.Headers.ContentType?.MediaType,
            "text/html",
            StringComparison.OrdinalIgnoreCase);

    private static DependencySpec[] GetMissingSpecs(string? fallbackDirectory, bool requireDiskCopy = false) =>
        RequiredSpecs
            .Where(spec => !IsDependencyAvailable(spec, fallbackDirectory, requireDiskCopy))
            .ToArray();

    private static bool IsDependencyAvailable(DependencySpec spec, string? fallbackDirectory, bool requireDiskCopy = false) =>
        (!requireDiskCopy && FindLoaded(AssemblyLoadContext.Default, spec.SimpleName) is not null)
        || FindVerifiedLocalDependency(spec, fallbackDirectory) is not null
        || typeof(EmbeddedDependencies).Assembly.GetManifestResourceInfo(
            ResourcePrefix + spec.FileName) is not null;

    private static Assembly? FindLoaded(AssemblyLoadContext context, string simpleName) =>
        context.Assemblies.FirstOrDefault(candidate =>
            string.Equals(candidate.GetName().Name, simpleName, StringComparison.Ordinal));

    private static string? FindVerifiedLocalDependency(DependencySpec spec, string? fallbackDirectory)
    {
        var cacheDir = Volatile.Read(ref dependencyDirectory);
        foreach (var directory in GetProbeDirectories(fallbackDirectory))
        {
            var candidate = Path.Combine(directory, spec.FileName);
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (VerifyFileIntegrity(candidate, spec))
            {
                return candidate;
            }

            // Self-heal corrupted or outdated files inside our managed cache directory.
            if (!string.IsNullOrWhiteSpace(cacheDir)
                && string.Equals(
                    Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(cacheDir).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(candidate);
            }
        }

        return null;
    }

    internal static bool VerifyFileIntegrity(string path, DependencySpec spec)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != spec.ExpectedBytes)
            {
                return false;
            }

            var fullPath = Path.GetFullPath(path);
            var writeTicks = info.LastWriteTimeUtc.Ticks;
            lock (StatusGate)
            {
                if (VerifiedFileCache.TryGetValue(spec.SimpleName, out var cached)
                    && string.Equals(cached.Path, fullPath, StringComparison.OrdinalIgnoreCase)
                    && cached.Length == info.Length
                    && cached.LastWriteUtcTicks == writeTicks)
                {
                    return true;
                }
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                81920,
                FileOptions.SequentialScan);
            var actual = SHA256.HashData(stream);
            if (!CryptographicOperations.FixedTimeEquals(actual, spec.ExpectedSha256Bytes))
            {
                return false;
            }

            lock (StatusGate)
            {
                VerifiedFileCache[spec.SimpleName] = (fullPath, info.Length, writeTicks);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<string> GetProbeDirectories(string? fallbackDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var cache = Volatile.Read(ref dependencyDirectory);
        if (!string.IsNullOrWhiteSpace(cache) && seen.Add(cache))
        {
            yield return cache;
        }

        if (!string.IsNullOrWhiteSpace(fallbackDirectory) && seen.Add(fallbackDirectory))
        {
            yield return fallbackDirectory;
        }

        var configured = Volatile.Read(ref pluginDirectory);
        if (!string.IsNullOrWhiteSpace(configured) && seen.Add(configured))
        {
            yield return configured;
        }

        var assemblyDirectory = Path.GetDirectoryName(typeof(EmbeddedDependencies).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(assemblyDirectory) && seen.Add(assemblyDirectory))
        {
            yield return assemblyDirectory;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BetterMusicControl/1.4.1.1");
        return client;
    }

    internal sealed record DependencySpec(
        string SimpleName,
        string FileName,
        long ExpectedBytes,
        string ExpectedSha256Hex,
        byte[] ExpectedSha256Bytes)
    {
        public static DependencySpec Create(string simpleName, long expectedBytes, string sha256Hex) =>
            new(
                simpleName,
                simpleName + ".dll",
                expectedBytes,
                sha256Hex,
                Convert.FromHexString(sha256Hex));
    }
}

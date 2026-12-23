using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterMusicControl;

/// <summary>
/// Resolves WinRT runtime assemblies into the Default ALC once per process so
/// plugin reloads never collide with CsWinRT's global registration.
/// </summary>
internal static class EmbeddedDependencies
{
    private const string ResourcePrefix = "BetterMusicControl.Embedded.";
    private const string ManifestUrl = "https://bmc.cn-nb2.rains3.com/dependencies.json";
    private const int MaxManifestBytes = 256 * 1024;
    private const long MaxDependencyBytes = 64L * 1024 * 1024;
    private static readonly string[] DependencyNames = ["WinRT.Runtime", "Microsoft.Windows.SDK.NET"];
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(120),
    };

    private static string? pluginDirectory;
    private static string? dependencyDirectory;

    [ModuleInitializer]
    internal static void Initialize()
    {
        var assembly = typeof(EmbeddedDependencies).Assembly;
        var context = AssemblyLoadContext.GetLoadContext(assembly) ?? AssemblyLoadContext.Default;
        context.Resolving += (_, name) => Resolve(name);
    }

    internal static void SetDirectories(string? pluginDir, string? cacheDir)
    {
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            Volatile.Write(ref pluginDirectory, pluginDir);
        }

        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            Volatile.Write(ref dependencyDirectory, cacheDir);
        }
    }

    internal static bool IsDependencyReady(string simpleName) =>
        simpleName is "WinRT.Runtime" or "Microsoft.Windows.SDK.NET"
        && IsDependencyAvailable(simpleName, fallbackDirectory: null);

    internal static async Task EnsureDependenciesAsync(
        string? fallbackDirectory,
        CancellationToken cancellationToken)
    {
        var missing = DependencyNames
            .Where(name => !IsDependencyAvailable(name, fallbackDirectory))
            .ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        var cacheDirectory = Volatile.Read(ref dependencyDirectory)
            ?? throw new InvalidOperationException("运行库缓存目录尚未初始化。");

        try
        {
            Directory.CreateDirectory(cacheDirectory);
            var manifestBytes = await DownloadManifestAsync(cancellationToken).ConfigureAwait(false);
            using var manifest = JsonDocument.Parse(manifestBytes);
            var files = manifest.RootElement.GetProperty("files");

            foreach (var simpleName in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsDependencyAvailable(simpleName, fallbackDirectory))
                {
                    continue;
                }

                var fileName = simpleName + ".dll";
                if (!files.TryGetProperty(fileName, out var entry))
                {
                    throw new InvalidDataException($"运行库清单缺少 {fileName}。");
                }

                var url = entry.GetProperty("url").GetString();
                var expectedHex = entry.GetProperty("sha256").GetString();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps
                    || !string.IsNullOrEmpty(uri.UserInfo))
                {
                    throw new InvalidDataException($"{fileName} 的下载地址不是有效的 HTTPS 地址。");
                }

                if (expectedHex is null || expectedHex.Length != 64 || !expectedHex.All(Uri.IsHexDigit))
                {
                    throw new InvalidDataException($"{fileName} 的 SHA-256 配置无效。");
                }

                var expectedHash = Convert.FromHexString(expectedHex);
                await DownloadDependencyAsync(
                    uri,
                    expectedHash,
                    Path.Combine(cacheDirectory, fileName),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"运行库下载或校验失败。请检查网络后重载插件，也可以手动将两个 DLL 放入：{cacheDirectory}",
                exception);
        }
    }

    private static async Task<byte[]> DownloadManifestAsync(CancellationToken cancellationToken)
    {
        using var response = await HttpClient.GetAsync(
            ManifestUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxManifestBytes)
        {
            throw new InvalidDataException("运行库清单超过大小限制。");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length > MaxManifestBytes)
        {
            throw new InvalidDataException("运行库清单超过大小限制。");
        }

        return bytes;
    }

    private static async Task DownloadDependencyAsync(
        Uri uri,
        byte[] expectedHash,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await HttpClient.GetAsync(
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxDependencyBytes)
            {
                throw new InvalidDataException($"{Path.GetFileName(targetPath)} 超过 64 MiB 大小限制。");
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
                var buffer = new byte[81920];
                long totalBytes = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytes += read;
                    if (totalBytes > MaxDependencyBytes)
                    {
                        throw new InvalidDataException($"{Path.GetFileName(targetPath)} 超过 64 MiB 大小限制。");
                    }

                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                var actualHash = hash.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException($"{Path.GetFileName(targetPath)} 的 SHA-256 校验失败。");
                }
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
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
            var winrt = EnsureSharedInDefault("WinRT.Runtime", fallbackDirectory);
            return simpleName == "WinRT.Runtime"
                ? winrt
                : EnsureSharedInDefault("Microsoft.Windows.SDK.NET", fallbackDirectory);
        }
    }

    private static Assembly? EnsureSharedInDefault(string simpleName, string? fallbackDirectory = null)
    {
        var defaultContext = AssemblyLoadContext.Default;
        var existing = FindLoaded(defaultContext, simpleName);
        if (existing != null)
        {
            return existing;
        }

        var localPath = FindLocalDependency(simpleName, fallbackDirectory);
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
            .GetManifestResourceStream(ResourcePrefix + simpleName + ".dll");
        if (stream is not null)
        {
            return defaultContext.LoadFromStream(stream);
        }

        return null;
    }

    private static bool IsDependencyAvailable(string simpleName, string? fallbackDirectory) =>
        FindLoaded(AssemblyLoadContext.Default, simpleName) is not null
        || FindLocalDependency(simpleName, fallbackDirectory) is not null
        || typeof(EmbeddedDependencies).Assembly.GetManifestResourceInfo(
            ResourcePrefix + simpleName + ".dll") is not null;

    private static Assembly? FindLoaded(AssemblyLoadContext context, string simpleName) =>
        context.Assemblies.FirstOrDefault(candidate =>
            string.Equals(candidate.GetName().Name, simpleName, StringComparison.Ordinal));

    private static string? FindLocalDependency(string simpleName, string? fallbackDirectory)
    {
        foreach (var directory in GetProbeDirectories(fallbackDirectory))
        {
            var candidate = Path.Combine(directory, simpleName + ".dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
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
}

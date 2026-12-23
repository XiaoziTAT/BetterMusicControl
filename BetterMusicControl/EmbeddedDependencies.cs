using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BetterMusicControl;

/// <summary>
/// Resolves WinRT runtime assemblies into the Default ALC once per process so
/// plugin reloads never collide with CsWinRT's global registration.
/// </summary>
internal static class EmbeddedDependencies
{
    private const string ResourcePrefix = "BetterMusicControl.Embedded.";
    private static string? pluginDirectory;

    [ModuleInitializer]
    internal static void Initialize()
    {
        var assembly = typeof(EmbeddedDependencies).Assembly;
        var context = AssemblyLoadContext.GetLoadContext(assembly) ?? AssemblyLoadContext.Default;
        context.Resolving += (_, name) => Resolve(name);
    }

    internal static void SetPluginDirectory(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Volatile.Write(ref pluginDirectory, directory);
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
        var existing = defaultContext.Assemblies.FirstOrDefault(candidate =>
            string.Equals(candidate.GetName().Name, simpleName, StringComparison.Ordinal));
        if (existing != null)
        {
            return existing;
        }

        using var stream = typeof(EmbeddedDependencies).Assembly
            .GetManifestResourceStream(ResourcePrefix + simpleName + ".dll");
        if (stream is not null)
        {
            return defaultContext.LoadFromStream(stream);
        }

        foreach (var directory in GetProbeDirectories(fallbackDirectory))
        {
            var candidate = Path.Combine(directory, simpleName + ".dll");
            if (File.Exists(candidate))
            {
                using var fileStream = new FileStream(
                    candidate,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return defaultContext.LoadFromStream(fileStream);
            }
        }

        return null;
    }

    private static IEnumerable<string> GetProbeDirectories(string? fallbackDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

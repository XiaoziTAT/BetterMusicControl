using BetterMusicControl.Core;

namespace BetterMusicControl;

internal sealed class DependencyService(ApplicationHost host, Func<CancellationToken> getToken,
    Func<string?> getPluginDirectory, Func<string> getConfigDirectory)
{
    private EmbeddedDependencies.DependencyRuntimeReport? dependencyReport;
    private IReadOnlyList<EmbeddedDependencies.DependencySourceProbeResult>? sourceProbeResults;
    private int dependencyCheckInProgress;
    private int sourceProbeInProgress;
    private string sourceProbeTimestamp = string.Empty;

    internal EmbeddedDependencies.DependencyRuntimeReport? DependencyReport => Volatile.Read(ref dependencyReport);
    internal IReadOnlyList<EmbeddedDependencies.DependencySourceProbeResult>? SourceProbeResults => Volatile.Read(ref sourceProbeResults);
    internal bool DependencyCheckInProgress => Volatile.Read(ref dependencyCheckInProgress) != 0 || EmbeddedDependencies.IsOperationInProgress;
    internal bool SourceProbeInProgress => Volatile.Read(ref sourceProbeInProgress) != 0;
    internal string SourceProbeTimestamp => Volatile.Read(ref sourceProbeTimestamp);

    internal void RefreshDependencyReportAsync(bool forceDiskRehash = true)
    {
        if (host.IsDisposed() || Interlocked.CompareExchange(ref dependencyCheckInProgress, 1, 0) != 0)
        {
            return;
        }

        var fallbackDir = getPluginDirectory();
        _ = Task.Run(() =>
        {
            try
            {
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash));
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref dependencyCheckInProgress, 0);
            }
        });
    }

    internal void ProbeDownloadSourcesAsync()
    {
        if (host.IsDisposed() || Interlocked.CompareExchange(ref sourceProbeInProgress, 1, 0) != 0)
        {
            return;
        }

        var token = getToken();
        _ = Task.Run(async () =>
        {
            try
            {
                var results = await EmbeddedDependencies.ProbeDownloadSourcesAsync(token).ConfigureAwait(false);
                Volatile.Write(ref sourceProbeResults, results);
                Volatile.Write(ref sourceProbeTimestamp, DateTime.Now.ToString("HH:mm:ss"));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                host.Log.Warning(ex, "Download source probe failed");
            }
            finally
            {
                Volatile.Write(ref sourceProbeInProgress, 0);
            }
        });
    }

    internal void RepairDependenciesAsync()
    {
        if (host.IsDisposed() || Interlocked.CompareExchange(ref dependencyCheckInProgress, 1, 0) != 0)
        {
            return;
        }

        var fallbackDir = getPluginDirectory();
        var token = getToken();
        _ = Task.Run(async () =>
        {
            try
            {
                await EmbeddedDependencies.EnsureDependenciesAsync(
                    fallbackDir,
                    onDownloadStarted: () => host.Chat("BetterMusicControl: 正在下载并校验缺失的 WinRT 运行库…"),
                    logInfo: msg => host.Log.Information(msg),
                    logWarn: msg => host.Log.Warning(msg),
                    cancellationToken: token,
                    ensureDiskCache: true).ConfigureAwait(false);
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash: true));
                host.Chat("BetterMusicControl: WinRT 运行库检查与校验完成。");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash: true));
                host.ChatError("BetterMusicControl: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref dependencyCheckInProgress, 0);
            }
        });
    }

    internal void OpenDependencyCacheFolder()
    {
        try
        {
            var dir = DependencyReport?.CacheDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Path.Combine(getConfigDirectory(), "dependencies");
            }

            Directory.CreateDirectory(dir);
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            host.ChatError("BetterMusicControl: 无法打开运行库目录 — " + ex.Message);
        }
    }

    public void Initialize(string? directory) =>
        Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(directory));
}

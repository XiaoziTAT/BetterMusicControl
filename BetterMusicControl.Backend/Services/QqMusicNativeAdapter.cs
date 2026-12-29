using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace BetterMusicControl.Services;

internal readonly record struct QqMusicNativeSnapshot(long SongId, bool IsRestoredTrack);

/// <summary>
/// QQ Music companion reader. It follows QQMusic.dll's verified instruction
/// patterns to read the current full web song id from process memory and uses
/// the client's own command-line IPC for actions SMTC cannot perform on QQ
/// Music (integer-second seeking and playback-order changes).
/// </summary>
internal sealed class QqMusicNativeAdapter : IDisposable
{
    private const string ProcessName = "QQMusic";
    private const string ModuleName = "QQMusic.dll";
    private const int MaximumModuleBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(1);

    private readonly object gate = new();
    private readonly byte[] header = new byte[1024];
    private readonly byte[] idBuffer = new byte[sizeof(long)];
    private readonly byte[] lowBuffer = new byte[sizeof(uint)];
    private Target? target;
    private ModuleImage? image;
    private long lastDiscoveryTick;
    private string playbackMode = "cycle";
    private int processId;
    private int disposed;

    public int ProcessId => Volatile.Read(ref processId);

    public bool IsAttached
    {
        get
        {
            lock (gate)
            {
                return target.HasValue && Volatile.Read(ref disposed) == 0;
            }
        }
    }

    /// <summary>
    /// QQ's playback order is not exposed as live SMTC capability. Start from
    /// the conventional list-repeat state and track the value whenever this
    /// adapter successfully applies a change.
    /// </summary>
    public string PlaybackMode => Volatile.Read(ref playbackMode);

    public bool TryRead(out QqMusicNativeSnapshot snapshot)
    {
        snapshot = default;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (target is { } cached)
            {
                if (TryReadAt(cached, out snapshot, out var targetAlive))
                {
                    return true;
                }

                if (targetAlive)
                {
                    return false;
                }
            }

            target = null;
            Volatile.Write(ref processId, 0);
            var now = Environment.TickCount64;
            if (lastDiscoveryTick != 0 && now - lastDiscoveryTick < DiscoveryInterval.TotalMilliseconds)
            {
                return false;
            }

            lastDiscoveryTick = now;
            if (Discover() is not { } discovered)
            {
                return false;
            }

            target = discovered;
            Volatile.Write(ref processId, discovered.ProcessId);
            return TryReadAt(discovered, out snapshot, out _);
        }
    }

    /// <summary>
    /// QQ Music's command protocol accepts integer seconds; it treats a value
    /// outside the duration as zero. Clamp to duration - 1s so a drag to the
    /// right edge restarts the track instead of seeking past its end.
    /// </summary>
    public bool TrySeek(TimeSpan requested, TimeSpan duration)
    {
        var seconds = Math.Floor(Math.Max(0, requested.TotalSeconds));
        if (duration > TimeSpan.Zero)
        {
            var maxSeconds = Math.Max(0, Math.Floor(duration.TotalSeconds) - 1);
            seconds = Math.Min(seconds, maxSeconds);
        }

        return RunClientCommand($"/seekto {(long)seconds}");
    }

    public bool TrySetPlaybackMode(string mode)
    {
        int value;
        switch (mode)
        {
            case "single":
                value = 1;
                break;
            case "order":
                value = 2;
                break;
            case "cycle":
                value = 3;
                break;
            case "random":
                value = 4;
                break;
            default:
                return false;
        }

        if (!RunClientCommand($"/playmode {value}"))
        {
            return false;
        }

        Volatile.Write(ref playbackMode, mode);
        return true;
    }

    /// <summary>
    /// Plays one concrete QQ catalog song. The client's parameter grammar is
    /// the same one used by its own automation bridge:
    /// /playbysongid cmd_count==1&amp;&amp;id_0==&lt;webid&gt;&amp;&amp;songtype_0==0.
    /// </summary>
    public bool TryPlaySongById(string songId)
    {
        if (string.IsNullOrWhiteSpace(songId)
            || songId.Length > 19
            || songId.Any(character => !char.IsAsciiDigit(character)))
        {
            return false;
        }

        return RunClientCommand($"/playbysongid cmd_count==1&&id_0=={songId}&&songtype_0==0");
    }

    /// <summary>
    /// Replaces QQ Music's active play queue (Cat 985) with
    /// <paramref name="orderedSongIds"/> and immediately starts playing
    /// <paramref name="orderedSongIds"/>[0] in a single silent IPC command.
    ///
    /// QQ Music's <c>HandlePlayBySongID</c> parses comma-separated song IDs in
    /// a single <c>cmd_count==1</c> entry (<c>id_0==a,b,c&amp;&amp;songtype_0==0,0,0</c>)
    /// as a full queue replacement (whereas multiple <c>cmd_count</c> entries or
    /// a single ID append into Cat 201 "试听列表"). Keep the total command line
    /// safely inside Windows' CreateProcessW limit so large playlists work
    /// reliably on every machine.
    /// </summary>
    public bool TryPlaySongsQueue(IReadOnlyList<string> orderedSongIds)
    {
        if (orderedSongIds is null || orderedSongIds.Count == 0)
        {
            return false;
        }

        const int maxSongs = 1500;
        const int maxArgsLength = 24000;
        var validIds = new List<string>(Math.Min(orderedSongIds.Count, maxSongs));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in orderedSongIds)
        {
            if (validIds.Count >= maxSongs)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(raw)
                || raw.Length > 19
                || !raw.All(char.IsAsciiDigit)
                || !seen.Add(raw))
            {
                continue;
            }

            validIds.Add(raw);
        }

        if (validIds.Count == 0)
        {
            return false;
        }

        if (validIds.Count == 1)
        {
            return TryPlaySongById(validIds[0]);
        }

        var idBuilder = new System.Text.StringBuilder(Math.Min(maxArgsLength, validIds.Count * 12));
        var typeBuilder = new System.Text.StringBuilder(validIds.Count * 2);
        var included = 0;
        const int prefixOverhead = 48; // "/playbysongid cmd_count==1&&id_0==&&songtype_0=="
        for (var i = 0; i < validIds.Count; i++)
        {
            var id = validIds[i];
            var extraLen = id.Length + 2 + (included > 0 ? 2 : 0); // id + "0" + two commas
            if (prefixOverhead + idBuilder.Length + typeBuilder.Length + extraLen > maxArgsLength && included > 0)
            {
                break;
            }

            if (included > 0)
            {
                idBuilder.Append(',');
                typeBuilder.Append(',');
            }

            idBuilder.Append(id);
            typeBuilder.Append('0');
            included++;
        }

        if (included <= 1)
        {
            return TryPlaySongById(validIds[0]);
        }

        var arguments = $"/playbysongid cmd_count==1&&id_0=={idBuilder}&&songtype_0=={typeBuilder}";
        if (RunClientCommand(arguments))
        {
            return true;
        }

        return TryPlaySongById(validIds[0]);
    }

    /// <summary>
    /// Starts one of the user's QQ Music playlists by its local Cat_nCatID.
    /// This is the same category play command used by QQ Music's own
    /// command-line/shortcut bridge and replaces the active queue with the
    /// selected playlist.
    /// </summary>
    public bool TryCatPlay(long categoryId)
    {
        return categoryId > 0 && RunClientCommand($"/catplay {categoryId}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lock (gate)
        {
            target = null;
            image = null;
            Volatile.Write(ref processId, 0);
        }
    }

    public bool TryGetValidatedProcessId(out int validatedProcessId)
    {
        validatedProcessId = 0;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (target is { } cached)
            {
                if (TryOpenTarget(cached, out var handle))
                {
                    handle.Dispose();
                    validatedProcessId = cached.ProcessId;
                    Volatile.Write(ref processId, cached.ProcessId);
                    return true;
                }

                target = null;
                Volatile.Write(ref processId, 0);
            }

            if (Discover() is not { } discovered)
            {
                return false;
            }

            target = discovered;
            Volatile.Write(ref processId, discovered.ProcessId);
            validatedProcessId = discovered.ProcessId;
            return true;
        }
    }

    private bool RunClientCommand(string arguments)
    {
        Target? cached;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (target is { } existing)
            {
                if (TryOpenTarget(existing, out var handle))
                {
                    handle.Dispose();
                    cached = existing;
                }
                else
                {
                    target = null;
                    Volatile.Write(ref processId, 0);
                    cached = null;
                }
            }
            else
            {
                cached = null;
            }

            if (cached is null && Discover() is { } discovered)
            {
                target = discovered;
                Volatile.Write(ref processId, discovered.ProcessId);
                cached = discovered;
            }
        }

        if (cached is not { } current)
        {
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = current.ExecutablePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(current.ExecutablePath) ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(start);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(2500))
            {
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private Target? Discover()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(ProcessName);
        }
        catch
        {
            return null;
        }

        try
        {
            using var current = Process.GetCurrentProcess();
            var sessionId = current.SessionId;
            // QQ Music spawns multiple Chromium/helper QQMusic.exe processes; do not
            // truncate at 4 or the main process hosting QQMusic.dll can be skipped.
            var candidates = processes
                .Where(process =>
                {
                    try
                    {
                        return process.SessionId == sessionId;
                    }
                    catch
                    {
                        return false;
                    }
                })
                .OrderByDescending(process =>
                {
                    try
                    {
                        return process.MainWindowHandle != nint.Zero ? 1 : 0;
                    }
                    catch
                    {
                        return 0;
                    }
                })
                .Take(32)
                .ToArray();
            if (candidates.Length == 0)
            {
                return null;
            }

            Target? usable = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    var module = candidate.Modules.Cast<ProcessModule>().FirstOrDefault(
                        item => item.ModuleName.Equals(ModuleName, StringComparison.OrdinalIgnoreCase));
                    if (module is null)
                    {
                        continue;
                    }

                    var layout = ReadLayout(module.FileName);
                    if (layout is not { } resolved || module.ModuleMemorySize != resolved.Version.ImageSize)
                    {
                        continue;
                    }

                    var executable = candidate.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(executable))
                    {
                        continue;
                    }

                    var discovered = new Target(
                        candidate.Id,
                        candidate.MainWindowHandle != nint.Zero,
                        module.BaseAddress.ToInt64(),
                        executable,
                        resolved);
                    if (!TryOpenTarget(discovered, out var handle))
                    {
                        continue;
                    }

                    handle.Dispose();
                    if (usable is { } previous)
                    {
                        if (previous.HasMainWindow && !discovered.HasMainWindow)
                        {
                            continue;
                        }

                        if (!previous.HasMainWindow && discovered.HasMainWindow)
                        {
                            usable = discovered;
                            continue;
                        }

                        // More than one real player process is ambiguous.
                        return null;
                    }

                    usable = discovered;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
                                               or UnauthorizedAccessException)
                {
                }
            }

            return usable;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private QqMusicModuleLayout? ReadLayout(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaximumModuleBytes)
            {
                return null;
            }

            if (image is { } cached
                && cached.Path == path
                && cached.Length == info.Length
                && cached.ModifiedUtc == info.LastWriteTimeUtc)
            {
                return cached.Layout;
            }

            var layout = QqMusicModuleLayout.Resolve(File.ReadAllBytes(path), CancellationToken.None);
            image = new ModuleImage(path, info.Length, info.LastWriteTimeUtc, layout);
            return layout;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private bool TryReadAt(Target current, out QqMusicNativeSnapshot snapshot, out bool targetAlive)
    {
        snapshot = default;
        targetAlive = false;
        try
        {
            if (!TryOpenTarget(current, out var process))
            {
                return false;
            }

            targetAlive = true;
            using (process)
            {
                var first = ReadSongId(process, current, out var restored);
                if (first is null)
                {
                    return false;
                }

                var second = ReadSongId(process, current, out _);
                if (second != first)
                {
                    return false;
                }

                snapshot = new QqMusicNativeSnapshot(first.Value, restored);
                return true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private bool TryOpenTarget(Target current, out SafeProcessHandle process)
    {
        process = NativeProcessMemory.OpenRead(current.ProcessId);
        if (!process.IsInvalid)
        {
            try
            {
                if (NativeProcessMemory.TryRead(process, current.BaseAddress, header)
                    && current.Layout.MatchesLoadedHeader(header))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        process.Dispose();
        return false;
    }

    private long? ReadSongId(SafeProcessHandle process, Target current, out bool restored)
    {
        restored = false;
        var baseAddress = current.BaseAddress;
        if (!NativeProcessMemory.TryRead(process, baseAddress + current.Layout.PlayingIdRva, idBuffer))
        {
            return null;
        }

        var playingId = BinaryPrimitives.ReadInt64LittleEndian(idBuffer);
        var restoredId = 0L;
        if (playingId == 0)
        {
            if (!NativeProcessMemory.TryRead(process, baseAddress + current.Layout.RestoredIdRva, idBuffer))
            {
                return null;
            }

            restoredId = BinaryPrimitives.ReadInt64LittleEndian(idBuffer);
            restored = restoredId != 0;
        }

        if (!NativeProcessMemory.TryRead(process, baseAddress + current.Layout.LowIdRva, lowBuffer))
        {
            return null;
        }

        var lowId = BinaryPrimitives.ReadUInt32LittleEndian(lowBuffer);
        var candidate = playingId != 0 ? playingId : restoredId;
        return candidate > 0 && lowId != 0 && unchecked((uint)candidate) == lowId
            ? candidate
            : null;
    }

    private readonly record struct Target(
        int ProcessId,
        bool HasMainWindow,
        long BaseAddress,
        string ExecutablePath,
        QqMusicModuleLayout Layout);

    private sealed record ModuleImage(
        string Path,
        long Length,
        DateTime ModifiedUtc,
        QqMusicModuleLayout? Layout);
}

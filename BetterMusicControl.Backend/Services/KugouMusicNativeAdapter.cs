using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterMusicControl.Services;

internal readonly record struct KugouNativeSnapshot(
    string Caption,
    int DurationMilliseconds,
    long PositionTicks,
    uint MixSongId,
    bool? InferredIsPlaying)
{
    public TimeSpan Position => TimeSpan.FromTicks(Math.Clamp(PositionTicks, 0, TimeSpan.FromMilliseconds(DurationMilliseconds).Ticks));

    public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMilliseconds);
}

/// <summary>
/// Native KuGou reader. Resolves the x64 kugou.dll player singleton from
/// instruction patterns in the installed module, then reads the live song
/// object from the running main process. Also implements KuGou's native seek
/// and playback-order window messages for the verified client builds.
///
/// Layout discovery and the native seek call are adapted from TaskbarLyrics,
/// AF Media Bar and Baka-Sky/Kugou-Music-TimeLine (all MIT licensed).
/// </summary>
internal sealed class KugouMusicNativeAdapter : IDisposable
{
    private const string ProcessName = "KuGou";
    private const string PlayerModuleName = "kugou.dll";
    private const string AudioModuleName = "kgplayer.dll";
    private const int MaximumModuleBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(1);
    private const int MaximumCaptionBytes = 512;

    private readonly object gate = new();
    private readonly byte[] header = new byte[1024];
    private readonly byte[] slot = new byte[sizeof(long)];
    private readonly byte[] playerHeader = new byte[0x38];
    private readonly byte[] song = new byte[KugouPlayerModuleLayout.MixSongIdOffset + sizeof(uint)];
    private readonly byte[] textBuffer = new byte[MaximumCaptionBytes];
    private Target? target;
    private ModuleImage? image;
    private long lastDiscoveryTick;
    private long lastAudioModuleProbeTick;
    private string playbackMode;
    private long nextModeFileCheckTick;
    private long modeOptimisticUntilTick;
    private long trackSampleTick;
    private uint trackSampleId;
    private long trackSamplePositionTicks;
    private bool? inferredPlaying;
    private int processId;
    private int disposed;

    public KugouMusicNativeAdapter()
    {
        playbackMode = TryReadStoredPlaybackMode() ?? "cycle";
    }

    public int ProcessId => Volatile.Read(ref processId);

    public bool CanSeek
    {
        get
        {
            lock (gate)
            {
                return Volatile.Read(ref disposed) == 0
                    && target is { } current
                    && current.Layout.SeekRootRva > 0;
            }
        }
    }

    public string PlaybackMode => Volatile.Read(ref playbackMode);

    public bool TryRead(out KugouNativeSnapshot snapshot)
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
                    RefreshAudioModuleIfNeededLocked();
                    RefreshPlaybackModeFromDisk();
                    return true;
                }

                if (targetAlive)
                {
                    RefreshAudioModuleIfNeededLocked();
                    RefreshPlaybackModeFromDisk();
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
            var read = TryReadAt(discovered, out snapshot, out _);
            if (read)
            {
                RefreshPlaybackModeFromDisk();
            }

            return read;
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

            if (EnsureValidatedTargetLocked() is not { } current)
            {
                return false;
            }

            validatedProcessId = current.ProcessId;
            return true;
        }
    }

    public bool TrySeek(TimeSpan requested, TimeSpan duration)
    {
        Target current;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (EnsureValidatedTargetLocked() is not { } validated)
            {
                return false;
            }

            if (validated.AudioBaseAddress == 0 || validated.AudioModuleSize <= 0)
            {
                RefreshAudioModuleIfNeededLocked(force: true);
                if (target is not { AudioBaseAddress: > 0, AudioModuleSize: > 0 } refreshed)
                {
                    return false;
                }

                validated = refreshed;
            }

            if (validated.Layout.SeekRootRva <= 0)
            {
                // SeekRootRva could not be resolved uniquely for this build;
                // fail closed instead of issuing an unverified remote call.
                return false;
            }

            current = validated;
        }

        var durationTicks = duration > TimeSpan.Zero ? duration.Ticks : 0L;
        var targetTicks = Math.Clamp(requested.Ticks, 0L, durationTicks > 0 ? durationTicks : long.MaxValue);
        if (!KugouRemoteCall.TrySeek(
                current.ProcessId,
                current.BaseAddress,
                current.AudioBaseAddress,
                current.AudioModuleSize,
                current.Layout,
                targetTicks))
        {
            return false;
        }

        lock (gate)
        {
            // Anchor the next reading so state immediately after the command
            // does not make the paused/playing inference jump.
            trackSampleTick = 0;
            inferredPlaying = null;
        }

        return true;
    }

    public bool TrySetPlaybackMode(string mode)
    {
        if (mode is not ("cycle" or "single" or "random" or "order"))
        {
            return false;
        }

        int targetPid;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            if (EnsureValidatedTargetLocked() is not { } validated)
            {
                return false;
            }

            targetPid = validated.ProcessId;
        }

        if (!KugouNativeWindow.TrySetPlaybackMode(targetPid, mode))
        {
            return false;
        }

        lock (gate)
        {
            Volatile.Write(ref playbackMode, mode);
            // KuGou flushes KuGou.ini lazily (observed up to ~13 seconds after
            // a footer-menu change). Keep the confirmed UI selection until the
            // persisted value catches up instead of briefly reverting.
            modeOptimisticUntilTick = Environment.TickCount64 + 20_000;
        }

        return true;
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

    private long nextValidationDiscoveryTick;

    private Target? EnsureValidatedTargetLocked()
    {
        if (target is { } existing)
        {
            if (TryOpenTarget(existing, out var handle))
            {
                handle.Dispose();
                Volatile.Write(ref processId, existing.ProcessId);
                return existing;
            }

            target = null;
            Volatile.Write(ref processId, 0);
        }

        var now = Environment.TickCount64;
        if (now < nextValidationDiscoveryTick)
        {
            return null;
        }

        if (Discover() is not { } discovered)
        {
            nextValidationDiscoveryTick = now + 3_000;
            return null;
        }

        nextValidationDiscoveryTick = 0;
        target = discovered;
        Volatile.Write(ref processId, discovered.ProcessId);
        return discovered;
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
            Target? usable = null;
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId != sessionId)
                    {
                        continue;
                    }

                    ProcessModule? playerModule = null;
                    ProcessModule? audioModule = null;
                    foreach (ProcessModule module in process.Modules)
                    {
                        if (module.ModuleName.Equals(PlayerModuleName, StringComparison.OrdinalIgnoreCase))
                        {
                            playerModule = module;
                        }
                        else if (module.ModuleName.Equals(AudioModuleName, StringComparison.OrdinalIgnoreCase))
                        {
                            audioModule = module;
                        }
                    }

                    if (playerModule is null
                        || (audioModule is null && !KugouNativeWindow.HasMainWindow(process.Id)))
                    {
                        continue;
                    }

                    var layout = ReadLayout(playerModule.FileName);
                    if (layout is not { } resolved || playerModule.ModuleMemorySize != resolved.Version.ImageSize)
                    {
                        continue;
                    }

                    var discovered = new Target(
                        process.Id,
                        playerModule.BaseAddress.ToInt64(),
                        audioModule?.BaseAddress.ToInt64() ?? 0,
                        audioModule?.ModuleMemorySize ?? 0,
                        resolved);
                    if (!TryOpenTarget(discovered, out var handle))
                    {
                        continue;
                    }

                    handle.Dispose();
                    if (usable is not null)
                    {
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

    private void RefreshAudioModuleIfNeededLocked(bool force = false)
    {
        if (target is not { AudioBaseAddress: 0 } current)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!force && lastAudioModuleProbeTick != 0 && now - lastAudioModuleProbeTick < 1000)
        {
            return;
        }

        lastAudioModuleProbeTick = now;
        try
        {
            using var proc = Process.GetProcessById(current.ProcessId);
            foreach (ProcessModule module in proc.Modules)
            {
                if (module.ModuleName.Equals(AudioModuleName, StringComparison.OrdinalIgnoreCase))
                {
                    target = current with
                    {
                        AudioBaseAddress = module.BaseAddress.ToInt64(),
                        AudioModuleSize = module.ModuleMemorySize,
                    };
                    return;
                }
            }
        }
        catch
        {
        }
    }

    private KugouPlayerModuleLayout? ReadLayout(string path)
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

            var layout = KugouPlayerModuleLayout.Resolve(File.ReadAllBytes(path), CancellationToken.None);
            image = new ModuleImage(path, info.Length, info.LastWriteTimeUtc, layout);
            return layout;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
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

    private bool TryReadAt(Target current, out KugouNativeSnapshot snapshot, out bool targetAlive)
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
                if (!TryReadRaw(process, current, out var raw))
                {
                    inferredPlaying = null;
                    return false;
                }

                var inferred = UpdatePlaybackInference(raw.MixSongId, raw.PositionTicks);
                snapshot = raw with { InferredIsPlaying = inferred };
                return true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private bool TryReadRaw(SafeProcessHandle process, Target current, out KugouNativeSnapshot snapshot)
    {
        snapshot = default;
        var baseAddress = current.BaseAddress;
        if (!NativeProcessMemory.TryRead(process, baseAddress + current.Layout.RootRva, slot))
        {
            return false;
        }

        var player = BinaryPrimitives.ReadInt64LittleEndian(slot);
        if (player <= 0x10000
            || !NativeProcessMemory.TryRead(process, player, playerHeader)
            || BinaryPrimitives.ReadInt64LittleEndian(playerHeader) != baseAddress + current.Layout.PlayerVtableRva)
        {
            return false;
        }

        var songAddress = BinaryPrimitives.ReadInt64LittleEndian(playerHeader.AsSpan(KugouPlayerModuleLayout.SongPointerOffset));
        if (songAddress <= 0x10000
            || !NativeProcessMemory.TryRead(process, songAddress, song)
            || BinaryPrimitives.ReadInt64LittleEndian(song) != baseAddress + current.Layout.SongVtableRva)
        {
            return false;
        }

        var durationMilliseconds = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(KugouPlayerModuleLayout.DurationOffset));
        var positionTicks = BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(KugouPlayerModuleLayout.PositionOffset));
        var mixSongId = BinaryPrimitives.ReadUInt32LittleEndian(song.AsSpan(KugouPlayerModuleLayout.MixSongIdOffset));
        if (durationMilliseconds is <= 0 or > 24 * 60 * 60 * 1000
            || positionTicks < 0
            || positionTicks > TimeSpan.FromMilliseconds(durationMilliseconds).Ticks + 2 * TimeSpan.TicksPerSecond)
        {
            return false;
        }

        var captionPointer = BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(KugouPlayerModuleLayout.CaptionPointerOffset));
        var caption = ReadCaption(process, captionPointer);

        // The player may replace the song pointer while switching tracks. A
        // second pointer check prevents a mixed snapshot from being displayed.
        if (!NativeProcessMemory.TryRead(process, player + KugouPlayerModuleLayout.SongPointerOffset, slot)
            || BinaryPrimitives.ReadInt64LittleEndian(slot) != songAddress)
        {
            return false;
        }

        snapshot = new KugouNativeSnapshot(
            caption,
            durationMilliseconds,
            Math.Min(positionTicks, TimeSpan.FromMilliseconds(durationMilliseconds).Ticks),
            mixSongId,
            null);
        return true;
    }

    private string ReadCaption(SafeProcessHandle process, long pointer)
    {
        if (pointer <= 0x10000)
        {
            return string.Empty;
        }

        var readLength = textBuffer.Length;
        if (!NativeProcessMemory.TryRead(process, pointer, textBuffer))
        {
            // A short UTF-16 string allocated near the end of a 4 KB page can
            // cross into an uncommitted next page, causing a full 512-byte read
            // to fail with ERROR_PARTIAL_COPY. Retry up to the page boundary.
            var remainingInPage = (int)(4096 - (pointer & 0xFFF));
            readLength = Math.Min(textBuffer.Length, remainingInPage & ~1);
            if (readLength < 2
                || !NativeProcessMemory.TryRead(process, pointer, textBuffer.AsSpan(0, readLength)))
            {
                return string.Empty;
            }
        }

        var text = Encoding.Unicode.GetString(textBuffer, 0, readLength);
        var end = text.IndexOf('\0');
        if (end >= 0)
        {
            text = text[..end];
        }
        else if (readLength < textBuffer.Length)
        {
            // Page-boundary partial read without a NUL terminator: reject truncated/unterminated data.
            return string.Empty;
        }

        if (text.Length == 0)
        {
            return string.Empty;
        }

        return text.Any(character => char.IsControl(character)) ? string.Empty : text.Trim();
    }

    private bool? UpdatePlaybackInference(uint mixSongId, long positionTicks)
    {
        var now = Environment.TickCount64;
        if (trackSampleTick == 0 || trackSampleId != mixSongId || positionTicks < trackSamplePositionTicks)
        {
            trackSampleTick = now;
            trackSampleId = mixSongId;
            trackSamplePositionTicks = positionTicks;
            return inferredPlaying;
        }

        var elapsed = now - trackSampleTick;
        var delta = positionTicks - trackSamplePositionTicks;
        if (elapsed >= 250)
        {
            if (delta > 0
                && delta <= elapsed * TimeSpan.TicksPerMillisecond * 2 + TimeSpan.TicksPerSecond)
            {
                inferredPlaying = true;
            }
            else if (delta == 0)
            {
                inferredPlaying = false;
            }

            trackSampleTick = now;
            trackSamplePositionTicks = positionTicks;
        }

        return inferredPlaying;
    }

    private long lastModeIniTicks;
    private long lastModeIniLength = -1;

    private void RefreshPlaybackModeFromDisk()
    {
        var now = Environment.TickCount64;
        if (now < nextModeFileCheckTick || now < modeOptimisticUntilTick)
        {
            return;
        }

        nextModeFileCheckTick = now + 1500;
        if (TryReadStoredPlaybackMode() is { } stored)
        {
            Volatile.Write(ref playbackMode, stored);
        }
    }

    private string? TryReadStoredPlaybackMode()
    {
        try
        {
            var overrideDirectory = Environment.GetEnvironmentVariable("MEDIA_CONTROL_KUGOU_DIR");
            var directory = !string.IsNullOrWhiteSpace(overrideDirectory)
                ? overrideDirectory
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "KuGou8");
            var path = Path.Combine(directory, "KuGou.ini");
            if (!File.Exists(path))
            {
                return null;
            }

            var info = new FileInfo(path);
            var stampTicks = info.LastWriteTimeUtc.Ticks;
            var stampLen = info.Length;
            if (stampTicks == lastModeIniTicks && stampLen == lastModeIniLength)
            {
                return null;
            }

            byte[] bytes;
            long streamLen;
            using (var stream = new FileStream(
                       path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                streamLen = stream.Length;
                if (streamLen is <= 0 or > 2 * 1024 * 1024)
                {
                    return null;
                }

                bytes = new byte[(int)streamLen];
                stream.ReadExactly(bytes);
            }

            foreach (var encoding in new[] { Encoding.Unicode, Encoding.UTF8 })
            {
                var mode = ParseStoredPlaybackMode(bytes, encoding);
                if (mode is not null)
                {
                    if (streamLen == stampLen)
                    {
                        lastModeIniTicks = stampTicks;
                        lastModeIniLength = stampLen;
                    }

                    return mode;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? ParseStoredPlaybackMode(byte[] bytes, Encoding encoding)
    {
        try
        {
            using var reader = new StreamReader(
                new MemoryStream(bytes, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
            var inPlaybackState = false;
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    inPlaybackState = line.Equals("[PlaybackState]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inPlaybackState)
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator < 0
                    || !line[..separator].Trim().Equals("PlaybackOrderMode", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return line[(separator + 1)..].Trim() switch
                {
                    "0" => "cycle",
                    "1" => "single",
                    "2" => "cycle",
                    "3" => "random",
                    "4" => "order",
                    _ => null,
                };
            }
        }
        catch
        {
        }

        return null;
    }

    private readonly record struct Target(
        int ProcessId,
        long BaseAddress,
        long AudioBaseAddress,
        int AudioModuleSize,
        KugouPlayerModuleLayout Layout);

    private sealed record ModuleImage(
        string Path,
        long Length,
        DateTime ModifiedUtc,
        KugouPlayerModuleLayout? Layout);
}

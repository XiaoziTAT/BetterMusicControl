using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BetterMusicControl.Services;

/// <summary>
/// NetEase's SMTC session reports a usable duration but keeps Position at zero.
/// The client's own log still records every real seek as
///   "setPlayingPosition",123.456
/// so watching the appended log bytes lets us notice seeks made directly in the
/// NetEase UI (not just the overlay's own seek). The log is byte-substituted
/// with a fixed 256-entry table; decoding it is cheap and incremental.
/// </summary>
internal sealed class NetEasePlaybackLogReader
{
    private static readonly Regex SeekRegex = new(
        "\"setPlayingPosition\"\\s*,\\s*(-?\\d+(?:\\.\\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ModeRegex = new(
        "新播放模式::\"\\s*,\\s*\"(\\w+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex StartRegex = new(
        "\"songId\"\\s*:\\s*\"(\\d+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DurationRegex = new(
        "\"songDuration\"\\s*:\\s*\"(\\d+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AudioPlayRegex = new(
        @"audio_player\.cpp\(\d+\)\]\s*Play\s+(\d+)(?:_[^|\s]+)?\|resume\|",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AudioPauseRegex = new(
        @"audio_player\.cpp\(\d+\)\]\s*Pause\s+(\d+)(?:_[^|\s]+)?\|pause\|",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PlayingPauseRegex = new(
        "\"pause\"\\s*,\\s*\"[^\"]*\"\\s*,\\s*\"(\\d+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly byte[] DecodeTable = CreateDecodeTable();
    private static readonly byte[] EncodeTable = CreateEncodeTable();
    private static readonly byte EncodedNewline = EncodeTable[0x0a];

    private string? logPath;
    private long offset;
    private byte[] carry = [];
    private bool initialized;
    private SeededPlayback? seededPlayback;

    private readonly record struct SeededPlayback(
        string SongId,
        TimeSpan PositionAtAnchor,
        long AnchorUptimeMs,
        bool WasPlaying,
        TimeSpan Duration);

    public readonly record struct SeekEvent(TimeSpan Position, DateTime EventUtc);
    public readonly record struct PlaybackStartEvent(DateTime EventUtc, string SongId);
    public readonly record struct LogEvents(SeekEvent? Seek, PlaybackStartEvent? Start);

    public string CurrentMode { get; private set; } = string.Empty;

    public bool TryEstimateCurrentPosition(
        string? expectedSongId,
        bool isCurrentlyPlaying,
        out TimeSpan position,
        out TimeSpan duration,
        bool allowUnknownSongId = false)
    {
        position = TimeSpan.Zero;
        duration = TimeSpan.Zero;
        if (seededPlayback is not { } seed)
        {
            return false;
        }

        if (string.IsNullOrEmpty(expectedSongId))
        {
            if (!allowUnknownSongId)
            {
                return false;
            }
        }
        else if (!string.Equals(expectedSongId, seed.SongId, StringComparison.Ordinal))
        {
            return false;
        }

        var nowUptime = Environment.TickCount64;
        if (seed.AnchorUptimeMs <= 0 || seed.AnchorUptimeMs > nowUptime + 5_000)
        {
            return false;
        }

        var pos = seed.PositionAtAnchor;
        if (seed.WasPlaying && isCurrentlyPlaying)
        {
            var elapsedMs = nowUptime - seed.AnchorUptimeMs;
            if (elapsedMs > 0 && elapsedMs < 6L * 3600 * 1000)
            {
                pos += TimeSpan.FromMilliseconds(elapsedMs);
            }
        }

        if (pos < TimeSpan.Zero)
        {
            pos = TimeSpan.Zero;
        }

        if (seed.Duration > TimeSpan.Zero && pos > seed.Duration)
        {
            pos = seed.Duration;
        }

        // One-shot cold-start seed: consume once so later track switches or
        // replaying the initial track never reuse stale startup timing.
        seededPlayback = null;
        position = pos;
        duration = seed.Duration;
        return true;
    }

    public void Initialize()
    {
        try
        {
            var path = FindLogPath();
            if (path is null)
            {
                return;
            }

            logPath = path;
            offset = new FileInfo(path).Length;
            carry = [];
            CurrentMode = string.Empty;
            seededPlayback = null;
            SeedFromLogTail(path);
            initialized = true;
        }
        catch
        {
            initialized = false;
        }
    }

    public LogEvents Poll()
    {
        try
        {
            if (!initialized)
            {
                Initialize();
                if (!initialized)
                {
                    return default;
                }
            }

            if (logPath is null)
            {
                initialized = false;
                return default;
            }

            byte[] chunk;
            using (var stream = new FileStream(
                       logPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                var length = stream.Length;
                if (length < offset)
                {
                    // The client rotated/recreated its log. If the new file is
                    // still compact, read from offset 0 so initial start/seek/mode
                    // lines written right after rotation are not dropped.
                    carry = [];
                    seededPlayback = null;
                    if (length <= 4 * 1024 * 1024)
                    {
                        offset = 0;
                    }
                    else
                    {
                        offset = length;
                        SeedFromLogTail(logPath);
                        return default;
                    }
                }

                if (length == offset)
                {
                    return default;
                }

                var count = (int)Math.Min(length - offset, 4 * 1024 * 1024);
                chunk = new byte[count];
                stream.Seek(offset, SeekOrigin.Begin);
                var read = 0;
                while (read < count)
                {
                    var n = stream.Read(chunk, read, count - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read < count)
                {
                    Array.Resize(ref chunk, read);
                }

                offset += read;
            }

            if (chunk.Length == 0)
            {
                return default;
            }

            var merged = new byte[carry.Length + chunk.Length];
            Buffer.BlockCopy(carry, 0, merged, 0, carry.Length);
            Buffer.BlockCopy(chunk, 0, merged, carry.Length, chunk.Length);

            var lastNewline = -1;
            for (var index = merged.Length - 1; index >= 0; index--)
            {
                if (merged[index] == EncodedNewline)
                {
                    lastNewline = index;
                    break;
                }
            }

            if (lastNewline < 0)
            {
                carry = merged.Length > 1024 * 1024 ? [] : merged;
                return default;
            }

            var text = Decode(merged.AsSpan(0, lastNewline));
            carry = merged.AsSpan(lastNewline + 1).ToArray();

            SeekEvent? latestSeek = null;
            PlaybackStartEvent? latestStart = null;
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                if (TryParseModeLine(line, out var mode))
                {
                    CurrentMode = mode;
                }

                var match = SeekRegex.Match(line);
                if (match.Success
                    && double.TryParse(
                        match.Groups[1].Value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var seconds)
                    && double.IsFinite(seconds)
                    && seconds >= 0
                    && seconds <= 86_400)
                {
                    latestSeek = new SeekEvent(TimeSpan.FromSeconds(seconds), EventTimeOf(line));
                    latestStart = null;
                    seededPlayback = null;
                    continue;
                }

                if (TryParseStartLine(line, out var songId))
                {
                    // A repeat of the same title loads the resource from zero
                    // again. It supersedes a setPlayingPosition equal to the
                    // duration that the client logs just before onPlayEnd.
                    latestStart = new PlaybackStartEvent(EventTimeOf(line), songId);
                    latestSeek = null;
                    seededPlayback = null;
                }
            }

            return new LogEvents(latestSeek, latestStart);
        }
        catch
        {
            // The client may be rotating/recreating the log; re-probe if missing.
            if (logPath is not null && !File.Exists(logPath))
            {
                initialized = false;
            }

            return default;
        }
    }

    private static bool TryParseStartLine(string line, out string songId)
    {
        songId = string.Empty;
        if (!line.Contains("native播放资源load完成，开始播放", StringComparison.Ordinal))
        {
            return false;
        }

        var match = StartRegex.Match(line);
        if (!match.Success)
        {
            return false;
        }

        songId = match.Groups[1].Value;
        return songId.Length > 0;
    }

    private void SeedFromLogTail(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= 0)
            {
                return;
            }

            // Scan backwards in 2 MB chunks (up to 10 MB total).
            // The newest chunk (last 2 MB) also reconstructs the active track's
            // real playback position (start + seeks + pauses + resumes) so initial
            // plugin startup mid-song syncs the progress bar and lyrics immediately.
            const int chunkSize = 2 * 1024 * 1024;
            const long maxScanBytes = 10L * 1024 * 1024;
            var remaining = Math.Min(stream.Length, maxScanBytes);
            var endPos = stream.Length;
            var buffer = new byte[chunkSize];
            var isNewestChunk = true;

            while (remaining > 0)
            {
                var toRead = (int)Math.Min(remaining, chunkSize);
                var startPos = endPos - toRead;
                stream.Seek(startPos, SeekOrigin.Begin);
                var read = 0;
                while (read < toRead)
                {
                    var n = stream.Read(buffer, read, toRead - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read == 0)
                {
                    break;
                }

                var decoded = Decode(buffer.AsSpan(0, read));
                var lines = decoded.Split('\n');

                if (isNewestChunk)
                {
                    isNewestChunk = false;
                    seededPlayback = ReconstructLatestPlayback(lines);
                }

                if (CurrentMode.Length == 0)
                {
                    var latestMode = string.Empty;
                    foreach (var line in lines)
                    {
                        if (TryParseModeLine(line, out var mode))
                        {
                            latestMode = mode;
                        }
                    }

                    if (latestMode.Length > 0)
                    {
                        CurrentMode = latestMode;
                    }
                }

                if (CurrentMode.Length > 0)
                {
                    return;
                }

                if (startPos <= 0)
                {
                    break;
                }

                // Overlap by 1 KB so a mode-switch line straddling two 2 MB chunks is not split.
                const int overlapBytes = 1024;
                var advance = Math.Max(1, toRead - overlapBytes);
                endPos -= advance;
                remaining -= advance;
            }
        }
        catch
        {
            // Fall back to default mode/position until the client writes its next event.
        }
    }

    private static SeededPlayback? ReconstructLatestPlayback(string[] lines)
    {
        var nowUptime = Environment.TickCount64;
        var activeSongId = string.Empty;
        var activeDuration = TimeSpan.Zero;
        var accumulatedPos = TimeSpan.Zero;
        long anchorUptimeMs = -1;
        var isPlaying = false;

        foreach (var line in lines)
        {
            if (line.Length < 16)
            {
                continue;
            }

            if (!TryParseUptimeMs(line, out var uptimeMs) || uptimeMs > nowUptime + 5_000)
            {
                continue;
            }

            if (TryParseStartLine(line, out var startSongId))
            {
                activeSongId = startSongId;
                accumulatedPos = TimeSpan.Zero;
                anchorUptimeMs = uptimeMs;
                isPlaying = true;
                activeDuration = TimeSpan.Zero;
                var durMatch = DurationRegex.Match(line);
                if (durMatch.Success && long.TryParse(durMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var durMs) && durMs > 0)
                {
                    activeDuration = TimeSpan.FromMilliseconds(durMs);
                }

                continue;
            }

            if (activeSongId.Length == 0)
            {
                continue;
            }

            if (line.Contains("setPlayingPosition", StringComparison.Ordinal))
            {
                var seekMatch = SeekRegex.Match(line);
                if (seekMatch.Success
                    && double.TryParse(seekMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    && double.IsFinite(seconds)
                    && seconds >= 0)
                {
                    accumulatedPos = TimeSpan.FromSeconds(seconds);
                    anchorUptimeMs = uptimeMs;
                }

                continue;
            }

            if (line.Contains("audio_player.cpp", StringComparison.Ordinal))
            {
                var pauseMatch = AudioPauseRegex.Match(line);
                if (pauseMatch.Success && string.Equals(pauseMatch.Groups[1].Value, activeSongId, StringComparison.Ordinal))
                {
                    if (isPlaying && anchorUptimeMs > 0 && uptimeMs > anchorUptimeMs)
                    {
                        var deltaMs = uptimeMs - anchorUptimeMs;
                        if (deltaMs < 6L * 3600 * 1000)
                        {
                            accumulatedPos += TimeSpan.FromMilliseconds(deltaMs);
                        }
                    }

                    isPlaying = false;
                    anchorUptimeMs = uptimeMs;
                    continue;
                }

                var playMatch = AudioPlayRegex.Match(line);
                if (playMatch.Success && string.Equals(playMatch.Groups[1].Value, activeSongId, StringComparison.Ordinal))
                {
                    if (!isPlaying)
                    {
                        isPlaying = true;
                        anchorUptimeMs = uptimeMs;
                    }

                    continue;
                }
            }
            else if (line.Contains("\"pause\"", StringComparison.Ordinal))
            {
                var pauseMatch = PlayingPauseRegex.Match(line);
                if (pauseMatch.Success && string.Equals(pauseMatch.Groups[1].Value, activeSongId, StringComparison.Ordinal))
                {
                    if (isPlaying && anchorUptimeMs > 0 && uptimeMs > anchorUptimeMs)
                    {
                        var deltaMs = uptimeMs - anchorUptimeMs;
                        if (deltaMs < 6L * 3600 * 1000)
                        {
                            accumulatedPos += TimeSpan.FromMilliseconds(deltaMs);
                        }
                    }

                    isPlaying = false;
                    anchorUptimeMs = uptimeMs;
                }
            }
        }

        if (activeSongId.Length == 0 || anchorUptimeMs <= 0)
        {
            return null;
        }

        return new SeededPlayback(activeSongId, accumulatedPos, anchorUptimeMs, isPlaying, activeDuration);
    }

    private static bool TryParseUptimeMs(string line, out long uptimeMs)
    {
        uptimeMs = 0;
        var close = line.IndexOf(']');
        if (close <= 1)
        {
            return false;
        }

        var parts = line.Substring(1, close - 1).Split(':');
        return parts.Length >= 4
            && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out uptimeMs)
            && uptimeMs > 0;
    }

    private static bool TryParseModeLine(string line, out string mode)
    {
        mode = string.Empty;
        if (!line.Contains("播放模式切换", StringComparison.Ordinal))
        {
            return false;
        }

        var match = ModeRegex.Match(line);
        if (!match.Success)
        {
            return false;
        }

        mode = match.Groups[1].Value switch
        {
            "playCycle" => "cycle",
            "playOneCycle" => "single",
            "playRandom" => "random",
            "playOrder" => "order",
            _ => string.Empty,
        };
        return mode.Length > 0;
    }

    private static DateTime EventTimeOf(string line)
    {
        try
        {
            var close = line.IndexOf(']');
            if (close > 1)
            {
                var parts = line.Substring(1, close - 1).Split(':');
                if (parts.Length >= 4
                    && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uptimeMs))
                {
                    var ageMs = Environment.TickCount64 - uptimeMs;
                    if (ageMs >= 0 && ageMs < 300_000)
                    {
                        return DateTime.UtcNow - TimeSpan.FromMilliseconds(ageMs);
                    }
                }
            }
        }
        catch
        {
            // Fall through to "now".
        }

        return DateTime.UtcNow;
    }

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        var decoded = new byte[bytes.Length];
        for (var index = 0; index < bytes.Length; index++)
        {
            decoded[index] = DecodeTable[bytes[index]];
        }

        return Encoding.UTF8.GetString(decoded);
    }

    private static byte[] CreateDecodeTable()
    {
        var table = new byte[256];
        for (var b = 0; b < 256; b++)
        {
            var high = b >> 4;
            var low = b & 0x0f;
            var hex = (high ^ ((low + 8) % 16)) % 16;
            table[b] = (byte)(hex * 16 + (b >> 6) * 4 + ((~high) & 3));
        }

        return table;
    }

    private static byte[] CreateEncodeTable()
    {
        var table = new byte[256];
        for (var b = 0; b < 256; b++)
        {
            table[DecodeTable[b]] = (byte)b;
        }

        return table;
    }

    private static string? FindLogPath()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vendorDirs = new List<string>();

        void AddRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(root.Trim());
                if (seen.Add(full))
                {
                    roots.Add(full);
                }
            }
            catch
            {
            }
        }

        AddRoot(Environment.GetEnvironmentVariable("MEDIA_CONTROL_NETEASE_DIR"));
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var baseDirectory in new[] { localAppData, roamingAppData })
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                continue;
            }

            foreach (var vendor in new[] { "Netease", "NetEase" })
            {
                var vendorDir = Path.Combine(baseDirectory, vendor);
                if (!Directory.Exists(vendorDir) || vendorDirs.Contains(vendorDir, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                vendorDirs.Add(vendorDir);
                AddRoot(Path.Combine(vendorDir, "CloudMusic"));
                try
                {
                    foreach (var directory in Directory.EnumerateDirectories(
                                 vendorDir,
                                 "CloudMusic*",
                                 SearchOption.TopDirectoryOnly))
                    {
                        AddRoot(directory);
                    }
                }
                catch
                {
                }
            }
        }

        foreach (var root in roots)
        {
            try
            {
                var path = Path.Combine(root, "cloudmusic.elog");
                if (File.Exists(path))
                {
                    return path;
                }
            }
            catch
            {
            }
        }

        // Best-effort search for a non-default data folder under NetEase's
        // per-user product directory (same roots used by the queue reader).
        foreach (var vendorDir in vendorDirs)
        {
            try
            {
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 5,
                    AttributesToSkip = 0,
                };
                foreach (var file in Directory.EnumerateFiles(vendorDir, "cloudmusic.elog", options))
                {
                    return file;
                }
            }
            catch
            {
            }
        }

        return null;
    }
}

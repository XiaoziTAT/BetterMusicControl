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

    private readonly object pollLock = new();
    private string? logPath;
    private long offset;
    private byte[] carry = [];
    private bool initialized;

    // Continuous millisecond-accurate playback timeline reconstructed from
    // NetEase's native audio_player.cpp + setPlayingPosition + load-complete
    // log entries. Unlike SMTC (which flips to Paused ~600ms BEFORE DirectSound
    // finishes its pause fade-out) or the soft "pause" JS log line, using the
    // real audio_player.cpp Pause/Play timestamps eliminates cumulative drift
    // across repeated pause/resume cycles and plugin reloads.
    private string trackedSongId = string.Empty;
    private TimeSpan trackedDuration = TimeSpan.Zero;
    private TimeSpan trackedAccumulatedPos = TimeSpan.Zero;
    private long trackedAnchorUptimeMs = -1;
    private bool trackedIsPlaying;
    private long trackedLastEventUptimeMs = -1;
    private bool hasSeenAudioPlayerEvents;
    private long pendingSoftPauseUptimeMs = -1;
    private long smtcMismatchSinceUptimeMs = -1;
    private long lastSeenRawUptimeMs = -1;

    public readonly record struct SeekEvent(TimeSpan Position, DateTime EventUtc);
    public readonly record struct PlaybackStartEvent(DateTime EventUtc, string SongId);
    public readonly record struct LogEvents(SeekEvent? Seek, PlaybackStartEvent? Start);

    private string currentMode = string.Empty;
    private bool? smtcEnabled;

    // Poll().Start is transient. This also covers a paused track on plugin reload.
    public string TrackedSongId
    {
        get { lock (pollLock) return trackedSongId; }
    }

    public string CurrentMode
    {
        get
        {
            lock (pollLock)
            {
                return currentMode;
            }
        }
        private set => currentMode = value;
    }

    public bool? SmtcEnabled
    {
        get
        {
            lock (pollLock)
            {
                return smtcEnabled;
            }
        }
        private set => smtcEnabled = value;
    }

    /// <summary>
    /// Returns the continuously tracked playback position for NetEase based on
    /// native audio_player.cpp Pause/Play, setPlayingPosition, and load-complete
    /// hardware-uptime timestamps. Returns false if the song does not match, if
    /// an overlay-initiated seek is newer than the latest log event, or if the
    /// log state disagrees with SMTC for more than 2.5 seconds (self-healing).
    /// </summary>
    public bool TryGetTrackedPosition(
        string? expectedSongId,
        bool smtcIsPlaying,
        long minEventUptimeMs,
        out TimeSpan position,
        out TimeSpan duration,
        bool allowUnknownSongId = false)
    {
        lock (pollLock)
        {
            return TryGetTrackedPositionUnlocked(
                expectedSongId,
                smtcIsPlaying,
                minEventUptimeMs,
                out position,
                out duration,
                allowUnknownSongId);
        }
    }

    private bool TryGetTrackedPositionUnlocked(
        string? expectedSongId,
        bool smtcIsPlaying,
        long minEventUptimeMs,
        out TimeSpan position,
        out TimeSpan duration,
        bool allowUnknownSongId)
    {
        position = TimeSpan.Zero;
        duration = TimeSpan.Zero;
        if (trackedSongId.Length == 0 || trackedAnchorUptimeMs <= 0)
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
        else if (!string.Equals(expectedSongId, trackedSongId, StringComparison.Ordinal))
        {
            return false;
        }

        if (minEventUptimeMs > 0 && trackedLastEventUptimeMs < minEventUptimeMs)
        {
            return false;
        }

        var nowUptime = Environment.TickCount64;
        if (trackedAnchorUptimeMs > nowUptime + 5_000)
        {
            return false;
        }

        // Legacy fallback: if an older NetEase build logs JS "pause" without
        // ever emitting audio_player.cpp Pause/Play lines, apply the soft pause
        // once the normal ~600ms fade-out window has clearly passed.
        if (!hasSeenAudioPlayerEvents
            && trackedIsPlaying
            && pendingSoftPauseUptimeMs > 0
            && nowUptime - pendingSoftPauseUptimeMs > 1_500)
        {
            if (pendingSoftPauseUptimeMs > trackedAnchorUptimeMs)
            {
                var deltaMs = pendingSoftPauseUptimeMs - trackedAnchorUptimeMs;
                if (deltaMs < 6L * 3600 * 1000)
                {
                    trackedAccumulatedPos += TimeSpan.FromMilliseconds(deltaMs);
                }
            }

            trackedIsPlaying = false;
            trackedAnchorUptimeMs = pendingSoftPauseUptimeMs;
            trackedLastEventUptimeMs = Math.Max(trackedLastEventUptimeMs, pendingSoftPauseUptimeMs);
            pendingSoftPauseUptimeMs = -1;
        }

        // Self-healing guard: during NetEase's normal ~600ms pause fade-out,
        // SMTC reports Paused while audio_player.cpp is still fading out. That
        // brief disagreement (< 2.5s) is expected and preserves exact audio time.
        // If SMTC and log state ever disagree for > 2.5s (e.g. a future client
        // log format change), yield back to the SMTC fallback clock cleanly.
        if (trackedIsPlaying != smtcIsPlaying)
        {
            if (smtcMismatchSinceUptimeMs < 0)
            {
                smtcMismatchSinceUptimeMs = nowUptime;
            }
            else if (nowUptime - smtcMismatchSinceUptimeMs > 2_500)
            {
                return false;
            }
        }
        else
        {
            smtcMismatchSinceUptimeMs = -1;
        }

        var pos = trackedAccumulatedPos;
        if (trackedIsPlaying)
        {
            var elapsedMs = nowUptime - trackedAnchorUptimeMs;
            if (elapsedMs > 0 && elapsedMs < 6L * 3600 * 1000)
            {
                pos += TimeSpan.FromMilliseconds(elapsedMs);
            }
        }

        if (pos < TimeSpan.Zero)
        {
            pos = TimeSpan.Zero;
        }

        if (trackedDuration > TimeSpan.Zero && pos > trackedDuration)
        {
            pos = trackedDuration;
        }

        position = pos;
        duration = trackedDuration;
        return true;
    }

    private void ResetTrackedPlayback()
    {
        trackedSongId = string.Empty;
        trackedDuration = TimeSpan.Zero;
        trackedAccumulatedPos = TimeSpan.Zero;
        trackedAnchorUptimeMs = -1;
        trackedIsPlaying = false;
        trackedLastEventUptimeMs = -1;
        pendingSoftPauseUptimeMs = -1;
        smtcMismatchSinceUptimeMs = -1;
        lastSeenRawUptimeMs = -1;
    }

    public void Initialize()
    {
        lock (pollLock)
        {
            InitializeUnlocked();
        }
    }

    private void InitializeUnlocked()
    {
        try
        {
            var path = FindLogPath();
            if (path is null)
            {
                return;
            }

            logPath = path;
            offset = 0;
            carry = [];
            CurrentMode = string.Empty;
            SmtcEnabled = null;
            ResetTrackedPlayback();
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
        lock (pollLock)
        {
            return PollUnlocked();
        }
    }

    private LogEvents PollUnlocked()
    {
        try
        {
            if (!initialized)
            {
                InitializeUnlocked();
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
                    ResetTrackedPlayback();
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
            var nowUptime = Environment.TickCount64;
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

                if (TryParseSmtcEnableLine(line, out var smtcEnabled))
                {
                    SmtcEnabled = smtcEnabled;
                }

                ApplyTimelineLine(line, nowUptime);

                if (line.Contains("setPlayingPosition", StringComparison.Ordinal))
                {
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
                        continue;
                    }
                }

                if (TryParseStartLine(line, out var songId))
                {
                    // A repeat of the same title loads the resource from zero
                    // again. It supersedes a setPlayingPosition equal to the
                    // duration that the client logs just before onPlayEnd.
                    latestStart = new PlaybackStartEvent(EventTimeOf(line), songId);
                    latestSeek = null;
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
            var snapshotLength = stream.Length;
            offset = snapshotLength;
            carry = [];
            if (snapshotLength <= 0)
            {
                return;
            }

            // Scan backwards in 2 MB chunks (up to 10 MB total).
            // Collect up to 3 chunks (6 MB) until we locate the latest track start
            // so even a long paused session reconstructs exact playback position
            // when replayed chronologically through ApplyTimelineLine.
            const int chunkSize = 2 * 1024 * 1024;
            const long maxScanBytes = 10L * 1024 * 1024;
            const int maxTimelineChunks = 3;
            var remaining = Math.Min(snapshotLength, maxScanBytes);
            var endPos = snapshotLength;
            var buffer = new byte[chunkSize];
            string[]? singleChunkLines = null;
            long singleChunkStartPos = 0;
            var timelineChunkCount = 0;
            long earliestTimelineStartPos = -1;
            var foundTimelineStart = false;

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

                if (endPos == snapshotLength)
                {
                    // Preserve any incomplete trailing line after the last newline
                    // so the next incremental Poll() continues seamlessly at snapshotLength.
                    var lastNl = -1;
                    for (var idx = read - 1; idx >= 0; idx--)
                    {
                        if (buffer[idx] == EncodedNewline)
                        {
                            lastNl = idx;
                            break;
                        }
                    }

                    if (lastNl < 0)
                    {
                        carry = read <= 1024 * 1024 ? buffer.AsSpan(0, read).ToArray() : [];
                        break;
                    }

                    if (lastNl + 1 < read)
                    {
                        var tailLen = read - (lastNl + 1);
                        carry = tailLen <= 1024 * 1024 ? buffer.AsSpan(lastNl + 1, tailLen).ToArray() : [];
                    }

                    read = lastNl;
                }
                else
                {
                    // Trim truncated trailing partial line (which may split a multi-byte UTF-8 sequence).
                    var lastNl = -1;
                    for (var idx = read - 1; idx >= 0; idx--)
                    {
                        if (buffer[idx] == EncodedNewline)
                        {
                            lastNl = idx;
                            break;
                        }
                    }

                    if (lastNl >= 0)
                    {
                        read = lastNl;
                    }
                }

                var decoded = Decode(buffer.AsSpan(0, read));
                var lines = decoded.Split('\n');

                if (!foundTimelineStart && timelineChunkCount < maxTimelineChunks)
                {
                    timelineChunkCount++;
                    earliestTimelineStartPos = startPos;
                    if (timelineChunkCount == 1)
                    {
                        singleChunkLines = lines;
                        singleChunkStartPos = startPos;
                    }
                    else
                    {
                        singleChunkLines = null;
                    }

                    for (var li = startPos > 0 ? 1 : 0; li < lines.Length; li++)
                    {
                        if (TryParseStartLine(lines[li], out _))
                        {
                            foundTimelineStart = true;
                            break;
                        }
                    }
                }

                if (CurrentMode.Length == 0)
                {
                    var latestMode = string.Empty;
                    for (var li = startPos > 0 ? 1 : 0; li < lines.Length; li++)
                    {
                        if (TryParseModeLine(lines[li], out var mode))
                        {
                            latestMode = mode;
                        }
                    }

                    if (latestMode.Length > 0)
                    {
                        CurrentMode = latestMode;
                    }
                }

                if (!SmtcEnabled.HasValue)
                {
                    bool? latestSmtc = null;
                    for (var li = startPos > 0 ? 1 : 0; li < lines.Length; li++)
                    {
                        if (TryParseSmtcEnableLine(lines[li], out var smtcEnabled))
                        {
                            latestSmtc = smtcEnabled;
                        }
                    }

                    if (latestSmtc.HasValue)
                    {
                        SmtcEnabled = latestSmtc;
                    }
                }

                if (CurrentMode.Length > 0
                    && SmtcEnabled.HasValue
                    && (foundTimelineStart || timelineChunkCount >= maxTimelineChunks))
                {
                    break;
                }

                if (startPos <= 0 || remaining <= toRead)
                {
                    break;
                }

                // Overlap by 16 KB so large JSON start/mode lines straddling 2 MB chunks are not split.
                const int overlapBytes = 16 * 1024;
                if (toRead <= overlapBytes)
                {
                    break;
                }

                var advance = toRead - overlapBytes;
                endPos -= advance;
                remaining -= advance;
            }

            var nowUptime = Environment.TickCount64;
            if (singleChunkLines is not null)
            {
                for (var li = singleChunkStartPos > 0 ? 1 : 0; li < singleChunkLines.Length; li++)
                {
                    ApplyTimelineLine(singleChunkLines[li], nowUptime);
                }
            }
            else if (earliestTimelineStartPos >= 0)
            {
                // Multi-chunk cold-start: read forward sequentially up to snapshotLength
                // without overlap so no line is ever duplicated or split across chunk boundaries.
                stream.Seek(earliestTimelineStartPos, SeekOrigin.Begin);
                var skipPartialFirstLine = earliestTimelineStartPos > 0;
                var replayCarry = Array.Empty<byte>();
                while (stream.Position < snapshotLength)
                {
                    var toRead = (int)Math.Min(snapshotLength - stream.Position, chunkSize);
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

                    if (read <= 0)
                    {
                        break;
                    }

                    var spanOffset = 0;
                    if (skipPartialFirstLine)
                    {
                        var firstNl = Array.IndexOf(buffer, EncodedNewline, 0, read);
                        if (firstNl < 0)
                        {
                            continue;
                        }

                        spanOffset = firstNl + 1;
                        skipPartialFirstLine = false;
                        if (spanOffset >= read)
                        {
                            continue;
                        }
                    }

                    var usableRead = read - spanOffset;
                    var merged = new byte[replayCarry.Length + usableRead];
                    if (replayCarry.Length > 0)
                    {
                        Buffer.BlockCopy(replayCarry, 0, merged, 0, replayCarry.Length);
                    }

                    Buffer.BlockCopy(buffer, spanOffset, merged, replayCarry.Length, usableRead);

                    var lastNewline = -1;
                    for (var idx = merged.Length - 1; idx >= 0; idx--)
                    {
                        if (merged[idx] == EncodedNewline)
                        {
                            lastNewline = idx;
                            break;
                        }
                    }

                    if (lastNewline < 0)
                    {
                        replayCarry = merged.Length > 1024 * 1024 ? [] : merged;
                        continue;
                    }

                    var replayText = Decode(merged.AsSpan(0, lastNewline));
                    replayCarry = merged.AsSpan(lastNewline + 1).ToArray();
                    foreach (var line in replayText.Split('\n'))
                    {
                        ApplyTimelineLine(line, nowUptime);
                    }
                }

                carry = replayCarry.Length <= 1024 * 1024 ? replayCarry : [];
            }
        }
        catch
        {
            // Fall back to default mode/position until the client writes its next event.
        }
    }

    private void ApplyTimelineLine(string line, long nowUptime)
    {
        if (line.Length < 16)
        {
            return;
        }

        if (!TryParseUptimeMs(line, out var uptimeMs) || uptimeMs > nowUptime + 5_000)
        {
            return;
        }

        if (lastSeenRawUptimeMs > 0 && uptimeMs + 5_000 < lastSeenRawUptimeMs)
        {
            // Windows hardware uptime reset across a reboot inside the same log file.
            ResetTrackedPlayback();
        }

        lastSeenRawUptimeMs = uptimeMs;

        if (TryParseStartLine(line, out var startSongId))
        {
            trackedSongId = startSongId;
            trackedAccumulatedPos = TimeSpan.Zero;
            trackedAnchorUptimeMs = uptimeMs;
            trackedIsPlaying = true;
            trackedLastEventUptimeMs = uptimeMs;
            pendingSoftPauseUptimeMs = -1;
            smtcMismatchSinceUptimeMs = -1;
            trackedDuration = TimeSpan.Zero;
            var durMatch = DurationRegex.Match(line);
            if (durMatch.Success
                && long.TryParse(durMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var durMs)
                && durMs > 0)
            {
                trackedDuration = TimeSpan.FromMilliseconds(durMs);
            }

            return;
        }

        if (trackedSongId.Length == 0)
        {
            return;
        }

        if (line.Contains("setPlayingPosition", StringComparison.Ordinal))
        {
            var seekMatch = SeekRegex.Match(line);
            if (seekMatch.Success
                && double.TryParse(seekMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds)
                && seconds >= 0
                && seconds <= 86_400)
            {
                trackedAccumulatedPos = TimeSpan.FromSeconds(seconds);
                trackedAnchorUptimeMs = uptimeMs;
                trackedLastEventUptimeMs = uptimeMs;
                pendingSoftPauseUptimeMs = -1;
            }

            return;
        }

        if (line.Contains("audio_player.cpp", StringComparison.Ordinal))
        {
            var pauseMatch = AudioPauseRegex.Match(line);
            if (pauseMatch.Success)
            {
                hasSeenAudioPlayerEvents = true;
                pendingSoftPauseUptimeMs = -1;
                if (string.Equals(pauseMatch.Groups[1].Value, trackedSongId, StringComparison.Ordinal))
                {
                    if (trackedIsPlaying && trackedAnchorUptimeMs > 0 && uptimeMs > trackedAnchorUptimeMs)
                    {
                        var deltaMs = uptimeMs - trackedAnchorUptimeMs;
                        if (deltaMs < 6L * 3600 * 1000)
                        {
                            trackedAccumulatedPos += TimeSpan.FromMilliseconds(deltaMs);
                        }
                    }

                    trackedIsPlaying = false;
                    trackedAnchorUptimeMs = uptimeMs;
                    trackedLastEventUptimeMs = uptimeMs;
                    smtcMismatchSinceUptimeMs = -1;
                }

                return;
            }

            var playMatch = AudioPlayRegex.Match(line);
            if (playMatch.Success)
            {
                hasSeenAudioPlayerEvents = true;
                pendingSoftPauseUptimeMs = -1;
                if (string.Equals(playMatch.Groups[1].Value, trackedSongId, StringComparison.Ordinal))
                {
                    if (!trackedIsPlaying)
                    {
                        trackedIsPlaying = true;
                        trackedAnchorUptimeMs = uptimeMs;
                        trackedLastEventUptimeMs = uptimeMs;
                        smtcMismatchSinceUptimeMs = -1;
                    }
                }

                return;
            }
        }
        else if (line.Contains("\"pause\"", StringComparison.Ordinal))
        {
            // NetEase 3.x logs JS "pause" ~600ms BEFORE DirectSound finishes its
            // fade-out and logs audio_player.cpp Pause. Never freeze early here;
            // only store a fallback timestamp for legacy builds that omit
            // audio_player.cpp entries altogether.
            var pauseMatch = PlayingPauseRegex.Match(line);
            if (pauseMatch.Success
                && string.Equals(pauseMatch.Groups[1].Value, trackedSongId, StringComparison.Ordinal)
                && trackedIsPlaying
                && pendingSoftPauseUptimeMs < 0)
            {
                pendingSoftPauseUptimeMs = uptimeMs;
            }
        }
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

    private static bool TryParseSmtcEnableLine(string line, out bool enabled)
    {
        enabled = false;
        const string marker = "[SMTCWrapper] SMTC enable=";
        var idx = line.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        var valueIdx = idx + marker.Length;
        if (valueIdx >= line.Length)
        {
            return false;
        }

        var ch = line[valueIdx];
        if (ch == '1')
        {
            enabled = true;
            return true;
        }

        if (ch == '0')
        {
            enabled = false;
            return true;
        }

        return false;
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

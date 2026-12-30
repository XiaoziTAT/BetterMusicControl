using System.Globalization;
using System.Text.RegularExpressions;
using BetterMusicControl.Core;
using static BetterMusicControl.Services.LyricsProvider;

namespace BetterMusicControl.Services;

internal static class LyricParser
{
    private static readonly Regex[] CreditLinePatterns =
    [
        new(@"^(词|曲|编曲|制作人|和音(?:编写)?|弦乐编写/弦乐|录音棚|录音师|音频编辑|混音室|混音师|母带处理工程师|词曲版权管理)(?:\s+[a-zA-Z /]{1,50})?\s*[:：]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^\s*(作词|作詞|作曲|编曲|編曲|制作人|製作人|制作|製作|监制|監製|总监制|總監製|出品人|混音|混音室|母带|母帶|母带工程|母帶工程|录音|錄音|录音室|錄音室|录音棚|錄音棚|人声录音|人聲錄音|人声编辑|人聲編輯|和声|和聲|和音|合音|配唱|演唱|原唱|出品|发行|發行|企划|企劃|统筹|統籌|策划|策劃|营销|營銷|版权|版權|粤语词|粵語詞|音乐总监|音樂總監|音响总监|音響總監|舞台总监|舞台總監|乐队总监|樂隊總監|音乐设计|音樂設計|乐谱|樂譜|弦乐|弦樂|键盘|鍵盤|长笛|長笛|吉他|贝斯|貝斯|打击乐|打擊樂|词|詞|曲|编|編)\s*[:：]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|lyricist|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|vocals?|performed|written|engineer(?:ed|ing)?|studio|op|sp|isrc)\b[^:：\r\n]{0,24}[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|performed|written)\s+by\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    public static LyricTrack Parse(string lrc, string? title = null)
    {
        var entries = new List<(TimeSpan Time, string Text)>();
        var offsetMs = 0.0;
        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var position = 0;
            var timestamps = new List<TimeSpan>();
            while (position < line.Length)
            {
                var tagStart = position;
                while (tagStart < line.Length && char.IsWhiteSpace(line[tagStart]))
                {
                    tagStart++;
                }

                if (tagStart >= line.Length || line[tagStart] != '[')
                {
                    break;
                }

                var close = line.IndexOf(']', tagStart + 1);
                if (close < 0)
                {
                    break;
                }

                var tag = line.AsSpan(tagStart + 1, close - tagStart - 1).Trim();
                if (TryParseTimestamp(tag, out var timestamp))
                {
                    timestamps.Add(timestamp);
                    position = close + 1;
                }
                else if (tag.StartsWith("offset:", StringComparison.OrdinalIgnoreCase)
                         && double.TryParse(
                             tag[7..].Trim(),
                             NumberStyles.Float,
                             CultureInfo.InvariantCulture,
                             out var parsedOffsetMs)
                         && double.IsFinite(parsedOffsetMs)
                         && Math.Abs(parsedOffsetMs) <= 60_000)
                {
                    offsetMs = parsedOffsetMs;
                    position = close + 1;
                }
                else if (timestamps.Count > 0)
                {
                    // Bracketed prefix after valid timestamp(s), e.g. "[00:12.34][Chorus] Hello":
                    // stop tag parsing without discarding the sung text.
                    break;
                }
                else
                {
                    position = close + 1;
                }
            }

            if (timestamps.Count == 0)
            {
                continue;
            }

            var text = line[position..].Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text.Contains("纯音乐，请欣赏", StringComparison.Ordinal)
                || text.Contains("纯音乐,请欣赏", StringComparison.Ordinal)
                || text.Contains("暂无歌词", StringComparison.Ordinal))
            {
                continue;
            }

            if (title is not null && timestamps[0].TotalSeconds < 5 && text.IndexOf(" - ", StringComparison.Ordinal) is > 0 and var split
                && TrackMatching.SameTitle(title, text[..split]))
            {
                continue;
            }

            if (IsCreditLine(text))
            {
                // Metadata lines are not sung lyrics. Ignoring them also lets
                // the candidate loop reject an Off Vocal version whose LRC has
                // only 作词/作曲/编曲 + 纯音乐.
                continue;
            }

            foreach (var timestamp in timestamps)
            {
                entries.Add((timestamp, text));
            }
        }

        if (Math.Abs(offsetMs) > 0.5 && entries.Count > 0)
        {
            // Standard LRC [offset:±ms]: positive shifts timestamps earlier,
            // negative shifts timestamps later.
            var shift = TimeSpan.FromMilliseconds(offsetMs);
            for (var i = 0; i < entries.Count; i++)
            {
                var adjusted = entries[i].Time - shift;
                if (adjusted < TimeSpan.Zero)
                {
                    adjusted = TimeSpan.Zero;
                }

                entries[i] = (adjusted, entries[i].Text);
            }
        }

        entries = entries.OrderBy(static e => e.Time).ToList();
        return entries.Count == 0 ? LyricTrack.Empty : new LyricTrack(entries);
    }

    private static bool TryParseTimestamp(ReadOnlySpan<char> tag, out TimeSpan timestamp)
    {
        timestamp = default;
        var text = tag.ToString().Replace(',', '.');
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var firstPart)
            || firstPart < 0)
        {
            return false;
        }

        // Three-part tags are the standard hours form, including tags without
        // fractional seconds such as [01:02:03]. Older versions treated the
        // latter as a non-standard mm:ss:ff form and displayed it 61 minutes
        // early. The normal LRC format already uses two parts for mm:ss.xx.
        if (parts.Length == 3 && parts[2].Contains('.', StringComparison.Ordinal))
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins)
                || mins is < 0 or >= 60
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs)
                || !double.IsFinite(secs)
                || secs < 0
                || secs > 60)
            {
                return false;
            }

            try
            {
                timestamp = TimeSpan.FromHours(firstPart) + TimeSpan.FromMinutes(mins) + TimeSpan.FromSeconds(secs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                || minutes is < 0 or >= 60
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var hourSeconds)
                || !double.IsFinite(hourSeconds)
                || hourSeconds < 0
                || hourSeconds > 60)
            {
                return false;
            }

            try
            {
                timestamp = TimeSpan.FromHours(firstPart)
                    + TimeSpan.FromMinutes(minutes)
                    + TimeSpan.FromSeconds(hourSeconds);
                return true;
            }
            catch
            {
                return false;
            }
        }

        var secondsText = parts[1];
        if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds)
            || seconds < 0
            || seconds > 60)
        {
            return false;
        }

        try
        {
            timestamp = TimeSpan.FromMinutes(firstPart) + TimeSpan.FromSeconds(seconds);
            return true;
        }
        catch
        {
            return false;
        }
    }


    private static bool IsCreditLine(string text)
    {
        foreach (var pattern in CreditLinePatterns)
        {
            if (pattern.IsMatch(text))
            {
                return true;
            }
        }

        return false;
    }

}

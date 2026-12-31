using System.Net;
using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal sealed partial class LyricsProvider
{
    internal const string QqPlayLyricMethod = "music.musichallSong.PlayLyricInfo.GetPlayLyricInfo";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool QqSuccess(JsonElement value, bool requireCode = false)
    {
        static bool Success(JsonElement field) => field.ValueKind is JsonValueKind.Number or JsonValueKind.String
            && field.ToString() == "0";
        return value.ValueKind == JsonValueKind.Object
            && (value.TryGetProperty("code", out var code) ? Success(code) : !requireCode)
            && (!value.TryGetProperty("retcode", out var ret) || Success(ret))
            && (!value.TryGetProperty("subcode", out var sub) || Success(sub));
    }

    private async Task<LyricTrack?> GetQqLrcAsync(QqTrack track, QqResult details, QqLyricsDiagnostics trace,
        CancellationToken token)
    {
        var hasMid = QqTrackIdentityResolver.ValidMid(details.SongMid);
        var verified = hasMid || details.VerifiedSongId > 0;
        if (hasMid)
        {
            trace.Route = track.SongMid == details.SongMid ? QqLyricRoute.QueueMid
                : trace.Candidates > 0 ? QqLyricRoute.SearchMid : QqLyricRoute.DetailMid;
            var direct = await QueryAsync("songmid=" + details.SongMid).ConfigureAwait(false);
            if (direct is not null) return direct;
            trace.Route = QqLyricRoute.PlayLyric;
            var alternate = await QueryAsync(null).ConfigureAwait(false);
            if (alternate is not null) return alternate;
            // Do not reinterpret the queue playback ID as a catalogue ID. A
            // numeric QQ ID is eligible only when a preceding detail response
            // independently verified it.
            if (details.VerifiedSongId <= 0) return null;
        }

        // The queue's playback ID is not QQ's catalogue ID. Only use a
        // numeric identifier obtained from a matching QQ detail response.
        var numeric = details.VerifiedSongId;
        if (numeric <= 0) return null;
        trace.Route = QqLyricRoute.VerifiedId;
        return await QueryAsync($"musicid={numeric}").ConfigureAwait(false);

        async Task<LyricTrack?> QueryAsync(string? key)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var lrc = key is null
                    ? await ReadPlayLyricAsync(details, timeout.Token).ConfigureAwait(false)
                    : await ReadPlainLyricAsync(key, details, timeout.Token).ConfigureAwait(false);
                if (lrc is null)
                {
                    trace.Fail(QqLyricStatus.ServiceError);
                    return null;
                }

                lrc = WebUtility.HtmlDecode(lrc).TrimStart('\uFEFF').ReplaceLineEndings("\n");
                var title = ExtractLrcHeaderTag(lrc, "ti");
                var artist = ExtractLrcHeaderTag(lrc, "ar");
                var (titleMatches, artistMatches) = QqTrackMatcher.CheckHeaders(track, details, title, artist, verified);
                if (!titleMatches || !artistMatches)
                {
                    trace.HeaderMismatch = !titleMatches && !artistMatches ? QqHeaderMismatch.TitleAndArtist
                        : !titleMatches ? QqHeaderMismatch.Title : QqHeaderMismatch.Artist;
                    trace.Fail(QqLyricStatus.HeaderConflict);
                    return null;
                }
                if (IsInstrumentalLrcText(lrc)) return LyricTrack.Empty;
                var parsed = LyricParser.Parse(lrc, title.Length > 0 ? title : track.Title);
                if (parsed.LineCount > 0) return parsed;
                trace.Fail(QqLyricStatus.NoTimeline);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { trace.Fail(QqLyricStatus.Timeout); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                or InvalidDataException or FormatException or DecoderFallbackException)
            {
                trace.Fail(QqLyricStatus.ServiceError);
            }
            return null;
        }
    }

    private async Task<string?> ReadPlainLyricAsync(string key, QqResult details, CancellationToken token)
    {
        var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=1&{key}&inCharset=utf8&outCharset=utf-8";
        using var doc = JsonDocument.Parse(await GetStringLimitedAsync(url, token).ConfigureAwait(false));
        return QqSuccess(doc.RootElement, requireCode: true) && MatchesResponseIdentity(doc.RootElement, details)
            ? Text(doc.RootElement, "lyric") : null;
    }

    // Only accept ordinary UTF-8 LRC text returned in a Base64 transport field.
    private async Task<string?> ReadPlayLyricAsync(QqResult details, CancellationToken token)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["comm"] = new { ct = 24, cv = 0 },
            [QqPlayLyricMethod] = new
            {
                module = "music.musichallSong.PlayLyricInfo", method = "GetPlayLyricInfo",
                param = new { songMid = details.SongMid, crypt = 0, ct = 24, cv = 0, lver = 0, qrc = 0, trans = 1, roma = 0 },
            },
        });
        using var doc = JsonDocument.Parse(await GetStringLimitedAsync(QqMusicEndpoint, token, body).ConfigureAwait(false));
        var result = Field(doc.RootElement, QqPlayLyricMethod);
        var data = Field(result, "data");
        if (!QqSuccess(doc.RootElement, true) || !QqSuccess(result, true) || !QqSuccess(data)
            || Field(data, "crypt").ToString() != "0" || !MatchesResponseIdentity(data, details)) return null;
        return StrictUtf8.GetString(Convert.FromBase64String(Text(data, "lyric")));
    }

    private static bool MatchesResponseIdentity(JsonElement data, QqResult details)
    {
        foreach (var field in data.EnumerateObject())
        {
            if (details.SongMid.Length > 0 && field.Name.Equals("songmid", StringComparison.OrdinalIgnoreCase)
                && field.Value.ToString() != details.SongMid) return false;
            if (details.VerifiedSongId > 0 && field.Name.Equals("songid", StringComparison.OrdinalIgnoreCase)
                && (!long.TryParse(field.Value.ToString(), out var number) || details.VerifiedSongId != number)) return false;
        }
        return true;
    }
}

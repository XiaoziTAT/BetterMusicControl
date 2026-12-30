using BetterMusicControl.Core;

namespace BetterMusicControl.Services;
internal sealed class NetEaseRecordingResolver(NetEaseQueueReader queueReader, LyricsProvider lyrics)
{
    private string netEaseLookupKey = string.Empty;
    private PlaylistItem? netEaseRecording;
    private long nextQueueRetryTick;

    public string? CachedId => netEaseRecording?.Id;
    public void Reset()
    {
        netEaseLookupKey = string.Empty;
        netEaseRecording = null;
    }

    public PlaylistItem? Resolve(string title, string artist, string album, int durationMs, int revision, string id)
    {
        var key = $"{title}\u001f{artist}\u001f{album}\u001f{durationMs}\u001f{id}\u001f{revision}";
        var now = Environment.TickCount64;
        if (key != netEaseLookupKey || now >= nextQueueRetryTick)
        {
            netEaseLookupKey = key;
            var queue = queueReader.TryRead(null, null);
            netEaseRecording = queue is null ? null : NetEaseQueueReader.ResolveRecording(
                queue.Items, title, artist, album, durationMs, id);
            // Queue saves can lag the ID change. Never keep the previous assignment.
            nextQueueRetryTick = now + (netEaseRecording is null ? 2500 : 30000);
        }

        var candidateId = netEaseRecording?.Id ?? string.Empty;
        if (candidateId.Length == 0 && id.Length > 0)
        {
            var existingDetail = lyrics.GetNetEaseDetail(id);
            if (existingDetail is not null && NetEaseQueueReader.MatchesTrack(existingDetail, title, artist))
                candidateId = id;
            else
                lyrics.RequestBySongId(id, title, artist);
        }
        if (candidateId.Length == 0 || !candidateId.All(char.IsAsciiDigit)) return netEaseRecording;
        lyrics.RequestBySongId(candidateId, title, artist);
        if (netEaseRecording is { CoverUrl.Length: > 0 }) return netEaseRecording;
        var detail = lyrics.GetNetEaseDetail(candidateId);
        return detail is not null && NetEaseQueueReader.MatchesTrack(detail, title, artist) ? detail : netEaseRecording;
    }
}

using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>Only the serialized refresh loop observes tracks. Sequence zero means no session.</summary>
internal sealed class PlaybackIdentity
{
    private string? source;
    private string title = "";
    private string artist = "";
    private string album = "";
    private string id = "";
    private long sequence;

    public void Disconnect() => source = null;

    public long Observe(string player, string songId, string name, string originalArtist, string albumName, bool restarted = false)
    {
        var bothKnown = id.Length > 0 && songId.Length > 0;
        var changed = restarted || !string.Equals(player, source, StringComparison.OrdinalIgnoreCase)
            || Different(title, name)
            || (bothKnown ? id != songId : Different(album, albumName) || ArtistChanged(artist, originalArtist));
        if (changed)
        {
            sequence++;
            id = title = artist = album = "";
        }

        source = player;
        // A short gap in the metadata must not erase the last confirmed evidence.
        if (songId.Length > 0) id = songId;
        if (name.Length > 0) title = name;
        if (originalArtist.Length > 0) artist = originalArtist;
        if (albumName.Length > 0) album = albumName;
        return sequence;
    }

    private static bool Different(string a, string b) =>
        a.Length > 0 && b.Length > 0 && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool ArtistChanged(string a, string b) => Different(a, b)
        && !TrackMatching.SameArtists(a, b, allowExtra: true)
        && !TrackMatching.SameArtists(b, a, allowExtra: true);
}

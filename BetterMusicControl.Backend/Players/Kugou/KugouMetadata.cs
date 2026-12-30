using BetterMusicControl.Core;

namespace BetterMusicControl.Services;
internal static class KugouMetadata
{
    /// <summary>
    /// KuGou's song-object caption is "artist - title". Prefer SMTC's split
    /// metadata when present, and only use the caption to fill in whichever
    /// piece SMTC did not provide.
    /// </summary>
    public static void FillFromCaption(string caption, ref string title, ref string artist)
    {
        var captionText = caption.Trim();
        var separator = captionText.IndexOf(" - ", StringComparison.Ordinal);
        if (separator <= 0 || separator >= captionText.Length - 3)
        {
            return;
        }

        var captionArtist = captionText[..separator].Trim();
        var captionTitle = captionText[(separator + 3)..].Trim();
        if (captionArtist.Length == 0 || captionTitle.Length == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
        {
            artist = captionArtist;
            title = captionTitle;
        }
        else if (string.IsNullOrWhiteSpace(title)
                 && string.Equals(artist.Trim(), captionArtist, StringComparison.OrdinalIgnoreCase))
        {
            title = captionTitle;
        }
        else if (string.IsNullOrWhiteSpace(artist)
                 && string.Equals(title.Trim(), captionTitle, StringComparison.OrdinalIgnoreCase))
        {
            artist = captionArtist;
        }
    }
}

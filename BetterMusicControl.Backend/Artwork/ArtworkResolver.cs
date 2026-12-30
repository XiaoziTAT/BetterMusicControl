using Windows.Media.Control;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;
internal sealed class ArtworkResolver(ArtworkCache artwork, LyricsProvider lyrics)
{
    private int lastCoverRevision;
    private long nextNetEaseCoverCheck;
    private string netEaseCoverUrl = string.Empty;
    private string cachedCoverTrackKey = string.Empty;
    private MediaOrigin cachedOrigin;
    private string cachedCoverPath = string.Empty;
    private string cachedBlurredPath = string.Empty;
    private long cachedCoverExistsCheckedTick;
    private long cachedBlurredExistsCheckedTick;
    private System.Numerics.Vector4 cachedCoverAccent;
    private long coverTrackSettleUntilTicks;
    private string prevTrackCoverForSettle = string.Empty;

    public void Reset()
    {
        cachedCoverTrackKey = string.Empty;
        cachedCoverPath = string.Empty;
        cachedBlurredPath = string.Empty;
        cachedCoverAccent = default;
        nextNetEaseCoverCheck = coverTrackSettleUntilTicks = 0;
        prevTrackCoverForSettle = netEaseCoverUrl = string.Empty;
    }

    public async Task<(string Path, string Blurred, System.Numerics.Vector4 Accent, MediaOrigin Origin, bool CacheHit)> ResolveAsync(
        MediaRefreshOptions options, GlobalSystemMediaTransportControlsSessionMediaProperties properties,
        ResolvedTrack resolved, int revision, CancellationToken token)
    {
        var externalTrackKey = resolved.CoverKey;
        var isNetEase = resolved.IsNetEase;
        var isQqMusic = resolved.QqResult is not null;
        var qqResult = resolved.QqResult;
        var netEaseUrl = resolved.NetEaseCover;
        var origin = MediaOrigin.Unknown;
        string coverPath;
        System.Numerics.Vector4 accent;
        string blurredPath;
        var coverTrackChanged = !string.Equals(externalTrackKey, cachedCoverTrackKey, StringComparison.Ordinal);
        if (isNetEase && (revision != lastCoverRevision || netEaseCoverUrl != netEaseUrl))
        {
            coverTrackChanged = true;
        }
        if (coverTrackChanged)
        {
            // Remember previous cover so if the new thumbnail already has a distinct
            // content hash we can finish settling immediately instead of re-reading for 2s.
            prevTrackCoverForSettle = cachedCoverPath;
            coverTrackSettleUntilTicks = Environment.TickCount64 + 2000;
            lastCoverRevision = revision;
            netEaseCoverUrl = netEaseUrl;
            nextNetEaseCoverCheck = 0;
        }

        var coverNowTicks = Environment.TickCount64;
        var cachedCoverValid = false;
        if (options.NeedsCover
            && (!isNetEase || coverNowTicks < nextNetEaseCoverCheck)
            && !coverTrackChanged
            && coverNowTicks >= coverTrackSettleUntilTicks
            && cachedCoverPath.Length > 0)
        {
            if (coverNowTicks - cachedCoverExistsCheckedTick < 5_000)
            {
                cachedCoverValid = true;
            }
            else if (File.Exists(cachedCoverPath))
            {
                cachedCoverExistsCheckedTick = coverNowTicks;
                cachedCoverValid = true;
            }
        }

        if (cachedCoverValid)
        {
            coverPath = cachedCoverPath;
            origin = cachedOrigin;
            if (options.NeedsAccent && cachedCoverAccent.W <= 0.01f)
            {
                cachedCoverAccent = artwork.GetAccent(coverPath, MediaTheme.CoverFallback);
            }

            accent = options.NeedsAccent ? cachedCoverAccent : default;
            if (options.NeedsBackdrop)
            {
                var blurredValid = cachedBlurredPath.Length > 0
                    && (coverNowTicks - cachedBlurredExistsCheckedTick < 5_000 || File.Exists(cachedBlurredPath));
                if (!blurredValid)
                {
                    cachedBlurredPath = artwork.GetBlurredBackdrop(coverPath);
                }

                if (cachedBlurredPath.Length > 0)
                {
                    cachedBlurredExistsCheckedTick = coverNowTicks;
                }
            }

            blurredPath = options.NeedsBackdrop ? cachedBlurredPath : string.Empty;
        }
        else
        {
            coverPath = string.Empty;
            if (options.NeedsCover && isNetEase && netEaseUrl.Length > 0)
            {
                // The thumbnail may still represent the previous song even after
                // SMTC announces the new title. Prefer the current queue album.
                var path = NativePlaylistCoverCache.ResolveUrl(netEaseUrl, artwork.CacheDirectory);
                if (File.Exists(path) && CoverImageProcessor.CanDecode(path))
                {
                    coverPath = path;
                    origin = MediaOrigin.NetEase;
                }
                nextNetEaseCoverCheck = coverNowTicks + (coverPath.Length > 0 ? 30_000 : path.Length > 0 ? 500 : 10_000);
            }
            if (options.NeedsCover && coverPath.Length == 0)
            {
                coverPath = await artwork.GetCoverAsync(properties, token, validateImage: isQqMusic || isNetEase);
                if (coverPath.Length > 0) origin = MediaOrigin.Smtc;
                if (isNetEase && netEaseUrl.Length == 0) nextNetEaseCoverCheck = coverNowTicks + 5000;
            }
            var usingQqFallback = false;
            if (options.NeedsCover && coverPath.Length == 0 && qqResult is { CoverUrl.Length: > 0 })
            {
                var fallback = NativePlaylistCoverCache.ResolveUrl(qqResult.CoverUrl, artwork.CacheDirectory);
                if (fallback.Length == 0)
                {
                    // An empty path denotes a failed download. A non-existent
                    // file with a path is still being fetched by the cache.
                    lyrics.ReportQqCoverFailure(qqResult.CoverUrl);
                }
                else if (File.Exists(fallback))
                {
                    if (CoverImageProcessor.CanDecode(fallback))
                    {
                        coverPath = fallback;
                        origin = Uri.TryCreate(qqResult.CoverUrl, UriKind.Absolute, out var uri) &&
                            uri.Host.EndsWith(".kugou.com", StringComparison.OrdinalIgnoreCase)
                            ? MediaOrigin.Kugou : MediaOrigin.QqMusic;
                        usingQqFallback = true;
                    }
                    else
                    {
                        lyrics.ReportQqCoverFailure(qqResult.CoverUrl);
                    }
                }
            }

            if (options.NeedsCover
                && coverPath.Length == 0
                && !string.IsNullOrWhiteSpace(resolved.KugouCover))
            {
                var nativeCover = NativePlaylistCoverCache.ResolveUrl(resolved.KugouCover, artwork.CacheDirectory);
                if (!string.IsNullOrEmpty(nativeCover) && File.Exists(nativeCover))
                {
                    coverPath = nativeCover;
                    origin = MediaOrigin.Kugou;
                }
            }
            accent = options.NeedsAccent
                ? artwork.GetAccent(coverPath, MediaTheme.CoverFallback)
                : default;
            blurredPath = options.NeedsBackdrop && coverPath.Length > 0
                ? artwork.GetBlurredBackdrop(coverPath)
                : string.Empty;
            if (coverPath.Length > 0)
            {
                if (!usingQqFallback && !string.Equals(coverPath, prevTrackCoverForSettle, StringComparison.OrdinalIgnoreCase))
                {
                    // Distinct thumbnail hash already received — end settle window early!
                    coverTrackSettleUntilTicks = 0;
                    prevTrackCoverForSettle = string.Empty;
                }

                cachedCoverTrackKey = externalTrackKey;
                cachedCoverPath = coverPath;
                cachedOrigin = origin;
                cachedCoverAccent = accent;
                cachedBlurredPath = blurredPath;
                cachedCoverExistsCheckedTick = Environment.TickCount64;
                cachedBlurredExistsCheckedTick = blurredPath.Length > 0 ? cachedCoverExistsCheckedTick : 0;
            }
            else if (!string.Equals(externalTrackKey, cachedCoverTrackKey, StringComparison.Ordinal))
            {
                cachedCoverTrackKey = string.Empty;
                cachedCoverPath = string.Empty;
                cachedBlurredPath = string.Empty;
                cachedCoverAccent = default;
            }
        }
        return (coverPath, blurredPath, accent, origin, cachedCoverValid);
    }
}

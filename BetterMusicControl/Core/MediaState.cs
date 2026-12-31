using System.Numerics;

namespace BetterMusicControl.Core;

public enum MediaOrigin { Unknown, Smtc, NetEase, QqMusic, Kugou, MetadataSearch }

// Only fixed categories and counters cross the diagnostics boundary.
public enum QqLyricStatus
{
    Loading, Ready, Instrumental, MissingIdentity, IdentityConflict, Ambiguous,
    HeaderConflict, NoTimeline, ServiceError, Unavailable, Timeout
}

public enum QqLyricRoute { None, QueueMid, DetailMid, SearchMid, VerifiedId, HeaderCheck, PlayLyric, Kugou, NetEase }
public enum QqHeaderMismatch { None, Title, Artist, TitleAndArtist }

public sealed record QqLyricDiagnostics(QqLyricStatus Status, QqLyricRoute Route, int Attempt,
    int ElapsedMs, int Candidates, bool CacheHit = false, QqLyricStatus? PrimaryFailure = null,
    bool LookupAttempted = false, int SearchItems = 0, int TitleMatches = 0, int ArtistMatches = 0,
    int DetailChecks = 0, int VerifiedDetails = 0, QqHeaderMismatch HeaderMismatch = QqHeaderMismatch.None);

/// <summary>An immutable snapshot read by the ImGui thread.</summary>
public sealed record MediaSnapshot
{
    // Optional additions to the JSON contract. Artist is a display label, never an identity.
    public long PlaybackSequence { get; init; }
    public string SongId { get; init; } = string.Empty;
    public string OriginalArtist { get; init; } = string.Empty;
    public bool HasSession { get; init; }
    public string SourceAppUserModelId { get; init; } = string.Empty;
    public string SourceDisplayName { get; init; } = "未检测到播放器";
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string AlbumTitle { get; init; } = string.Empty;
    public bool IsPlaying { get; init; }
    public bool CanPlayPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }
    public bool CanSeek { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public long PositionSampledAtTick { get; init; }
    public MediaOrigin CoverOrigin { get; init; }
    public MediaOrigin LyricOrigin { get; init; }
    public QqLyricDiagnostics? QqLyrics { get; init; }
    public bool CoverCacheHit { get; init; }
    public string CoverPath { get; init; } = string.Empty;
    public string BlurredCoverPath { get; init; } = string.Empty;
    public Vector4 CoverAccent { get; init; }
    public string LyricText { get; init; } = string.Empty;
    public int LyricLineIndex { get; init; } = -1;
    public double LyricLineStartSeconds { get; init; }
    public double LyricLineDurationSeconds { get; init; }
    public string NextLyricText { get; init; } = string.Empty;
    public int NextLyricLineIndex { get; init; } = -1;
    public double NextLyricStartSeconds { get; init; }
    public double NextLyricDurationSeconds { get; init; }
    public string PlaybackMode { get; init; } = string.Empty;
    public float VolumePercent { get; init; }
    public bool HasVolume { get; init; }
    public bool IsMuted { get; init; }
    public string Error { get; init; } = string.Empty;

    public static MediaSnapshot Initial { get; } = new();
}

public sealed record MediaRefreshOptions(
    string PreferredPlayer,
    string ThemeMode,
    bool ShowAlbumArt,
    bool ShowCoverBackdrop)
{
    public bool NeedsCover => ShowAlbumArt || NeedsAccent;
    public bool NeedsAccent => ThemeMode == ThemeOptions.Cover;
    public bool NeedsBackdrop => ThemeMode == ThemeOptions.Cover && ShowCoverBackdrop;
}

public static class MediaTheme
{
    public static readonly Vector4 CoverFallback = new(0.16f, 0.38f, 0.43f, 1f);
    public static readonly Vector4 NeutralAccent = new(0.14f, 0.30f, 0.34f, 1f);

    public static Vector4 SelectAccent(string? themeMode, Vector4 custom, Vector4 coverAccent)
    {
        return ThemeOptions.Normalize(themeMode) switch
        {
            ThemeOptions.Custom => new Vector4(custom.X, custom.Y, custom.Z, 1f),
            ThemeOptions.Neutral => NeutralAccent,
            _ => coverAccent.W > 0.01f ? coverAccent : CoverFallback,
        };
    }

    public static Vector4 ToGlassSurface(Vector4 color, float opacity) =>
        new(color.X * 0.20f, color.Y * 0.24f, color.Z * 0.30f, opacity);
}

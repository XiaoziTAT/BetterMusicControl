using BetterMusicControl.Core;

namespace BetterMusicControl;

// One immutable reference per command. A late failure must never cancel a newer command.
internal sealed record PlaybackFeedback(long Sequence, bool IsPlaying, long Until)
{
    public bool AppliesTo(MediaSnapshot state, long now) =>
        state.HasSession && state.PlaybackSequence == Sequence && now < Until;
}

internal sealed record VolumeFeedback(string Source, float Target, long Until)
{
    public bool SamePlayer(MediaSnapshot state) => state.HasSession &&
        string.Equals(state.SourceAppUserModelId, Source, StringComparison.OrdinalIgnoreCase);

    public bool AppliesTo(MediaSnapshot state, long now) => SamePlayer(state) &&
        state.HasVolume && now < Until && MathF.Abs(state.VolumePercent - Target) > 1f;
}

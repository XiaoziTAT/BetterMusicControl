using BetterMusicControl.Core;

namespace BetterMusicControl;

internal interface IPlaybackActions
{
    long TrackSwitchNonce { get; }
    bool IsTrackSwitchResetActive(MediaSnapshot state);
    Task SeekToAsync(TimeSpan position);
    Task SetVolumeAsync(float volumePercent);
    Task SetMutedAsync(bool muted);
}

using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

internal sealed class SessionEventMonitor(CancellationToken lifetime,
    Func<MediaRefreshOptions, CancellationToken, Task> refreshAsync)
{
    private GlobalSystemMediaTransportControlsSession? subscribedSession;
    private MediaRefreshOptions? lastRefreshOptions;
    private int eventRefreshPending;
    private int mediaRevision;
    public int Revision => Volatile.Read(ref mediaRevision);
    public void SetOptions(MediaRefreshOptions options) => Volatile.Write(ref lastRefreshOptions, options);

    public void AttachSessionEvents(GlobalSystemMediaTransportControlsSession? target)
    {
        if (lifetime.IsCancellationRequested)
        {
            DetachSessionEvents();
            return;
        }

        if (ReferenceEquals(Volatile.Read(ref subscribedSession), target))
        {
            return;
        }

        DetachSessionEvents();
        if (target is null)
        {
            return;
        }

        var mediaAttached = false;
        var playbackAttached = false;
        var timelineAttached = false;
        try
        {
            target.MediaPropertiesChanged += OnMediaPropertiesChanged;
            mediaAttached = true;
            target.PlaybackInfoChanged += OnSmtcSessionChanged;
            playbackAttached = true;
            target.TimelinePropertiesChanged += OnSmtcSessionChanged;
            timelineAttached = true;
            Interlocked.Exchange(ref subscribedSession, target);
            if (lifetime.IsCancellationRequested)
            {
                DetachSessionEvents();
            }
        }
        catch
        {
            if (timelineAttached)
            {
                try { target.TimelinePropertiesChanged -= OnSmtcSessionChanged; } catch { }
            }

            if (playbackAttached)
            {
                try { target.PlaybackInfoChanged -= OnSmtcSessionChanged; } catch { }
            }

            if (mediaAttached)
            {
                try { target.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
            }
        }
    }

    public void DetachSessionEvents()
    {
        var prev = Interlocked.Exchange(ref subscribedSession, null);
        if (prev is null)
        {
            return;
        }

        try { prev.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { prev.PlaybackInfoChanged -= OnSmtcSessionChanged; } catch { }
        try { prev.TimelinePropertiesChanged -= OnSmtcSessionChanged; } catch { }
    }

    private Action? onSessionChanged;
    public void SetSessionChangedCallback(Action? callback) => Volatile.Write(ref onSessionChanged, callback);

    public void RequestRefresh() => ScheduleEventRefresh();

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        Interlocked.Increment(ref mediaRevision);
        ScheduleEventRefresh();
    }

    private void OnSmtcSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args) =>
        ScheduleEventRefresh();

    private void ScheduleEventRefresh()
    {
        // Event-driven fast sync: coalesce bursty WinRT events within 45ms and
        // wake the plugin's single-flight RefreshPump instead of running a
        // duplicate unconsumed full refresh inside the backend.
        if (lifetime.IsCancellationRequested || Volatile.Read(ref lastRefreshOptions) is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref eventRefreshPending, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(45, lifetime).ConfigureAwait(false);
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                var cb = Volatile.Read(ref onSessionChanged);
                if (cb is not null)
                {
                    cb();
                }
                else if (Volatile.Read(ref lastRefreshOptions) is { } opts)
                {
                    await refreshAsync(opts, lifetime).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref eventRefreshPending, 0);
            }
        });
    }
}

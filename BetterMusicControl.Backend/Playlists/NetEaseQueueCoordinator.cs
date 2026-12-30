using static BetterMusicControl.Services.QueuePlanning;
using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

internal sealed class NetEaseQueueCoordinator(NetEaseQueueReader queueReader,
    NetEasePlaybackLogReader playbackLog, CancellationToken lifetime)
{
    private readonly object netEaseQueueCacheGate = new();
    private CancellationTokenSource? playlistRebuildCts;
    private PlaylistSnapshot? cachedNetEaseQueue;
    private long cachedNetEaseQueueAtTicks;

    public void Remember(PlaylistSnapshot playlist)
    {
        lock (netEaseQueueCacheGate)
        {
            cachedNetEaseQueue = playlist;
            cachedNetEaseQueueAtTicks = Environment.TickCount64;
        }
    }

    public void InvalidateCachedNetEaseQueue()
    {
        lock (netEaseQueueCacheGate)
        {
            cachedNetEaseQueue = null;
            cachedNetEaseQueueAtTicks = 0;
        }
    }

    public void CancelPlaylistRebuild()
    {
        var previous = Interlocked.Exchange(ref playlistRebuildCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
            }
        }
    }

    public PlaylistSnapshot? GetCachedNetEaseQueue(string? currentTitle, string? currentArtist)
    {
        lock (netEaseQueueCacheGate)
        {
            if (cachedNetEaseQueue is null
                || Environment.TickCount64 - cachedNetEaseQueueAtTicks > 30_000)
            {
                return null;
            }

            return new PlaylistSnapshot
            {
                PlaylistName = cachedNetEaseQueue.PlaylistName,
                Items = cachedNetEaseQueue.Items.ToList(),
                CurrentIndex = NetEaseQueueReader.FindCurrentIndex(cachedNetEaseQueue.Items, currentTitle, currentArtist, playbackLog.TrackedSongId),
            };
        }
    }

    public void ScheduleConditionalNetEaseQueueRebuild(List<string> orderedIds, int expectedMinCount)
    {
        if (orderedIds.Count <= 1 || expectedMinCount <= 1)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // NetEase 3.x preserves the full playingList across play/song;
                // only legacy NetEase 2.x shrinks playingList to 1 track. Check
                // disk state first so 3.x never suffers unnecessary extra bridge calls.
                await Task.Delay(850, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var live = queueReader.TryRead(null, null);
                if (live is not null && live.Items.Count >= expectedMinCount)
                {
                    return;
                }

                await RebuildNetEaseQueueChunkedAsync(orderedIds, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref playlistRebuildCts, null, cts);
                try
                {
                    cts.Dispose();
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    public void ScheduleNetEaseQueueRebuild(List<string> orderedIds, int initialDelayMs = 750)
    {
        if (orderedIds.Count <= 1)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(initialDelayMs, token).ConfigureAwait(false);
                await RebuildNetEaseQueueChunkedAsync(orderedIds, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref playlistRebuildCts, null, cts);
                try
                {
                    cts.Dispose();
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    private async Task RebuildNetEaseQueueChunkedAsync(List<string> orderedIds, CancellationToken token)
    {
        // Keep each base64-encoded orpheus:// URI well under Windows'
        // ShellExecuteExW ~2083-char URI ceiling (~50 song IDs ≈ 1050 chars).
        // NetEase's addToNext inserts each batch immediately AFTER the currently
        // playing song, so sending chunks in REVERSE order yields the exact
        // sequential order [clicked, next, ..., prev] in playingList!
        const int chunkSize = 50;
        var chunks = new List<List<string>>();
        for (var start = 1; start < orderedIds.Count; start += chunkSize)
        {
            var count = Math.Min(chunkSize, orderedIds.Count - start);
            chunks.Add(orderedIds.GetRange(start, count));
        }

        for (var c = chunks.Count - 1; c >= 0; c--)
        {
            token.ThrowIfCancellationRequested();
            if (lifetime.IsCancellationRequested)
            {
                return;
            }

            if (!NetEaseSeekBridge.TryPlaylistAddToNext(chunks[c]))
            {
                break;
            }

            if (c > 0)
            {
                await Task.Delay(240, token).ConfigureAwait(false);
            }
        }

        InvalidateCachedNetEaseQueue();
    }
}

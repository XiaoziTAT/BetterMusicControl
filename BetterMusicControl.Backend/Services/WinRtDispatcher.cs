using System.Collections.Concurrent;

namespace BetterMusicControl.Services;

/// <summary>
/// GSMTC session objects are tied to the thread/apartment that created them.
/// The module polls on a worker thread but buttons are clicked on the render
/// thread, so every WinRT operation is marshalled to this one dedicated
/// message-loop thread. Its SynchronizationContext also brings continuations
/// after WinRT awaits back to the same thread.
/// </summary>
internal sealed class WinRtDispatcher : IDisposable
{
    private readonly BlockingCollection<Action> queue = new();
    private readonly Thread thread;
    private int disposed;

    public WinRtDispatcher()
    {
        thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "MediaControlOverlay.WinRT",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Volatile.Read(ref disposed) != 0 || !TryPost(async () =>
            {
                try
                {
                    completion.TrySetResult(await action());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            }))
        {
            completion.TrySetException(new ObjectDisposedException(nameof(WinRtDispatcher)));
        }

        return completion.Task;
    }

    public Task InvokeAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Volatile.Read(ref disposed) != 0 || !TryPost(async () =>
            {
                try
                {
                    await action();
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            }))
        {
            completion.TrySetException(new ObjectDisposedException(nameof(WinRtDispatcher)));
        }

        return completion.Task;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }

        if (Thread.CurrentThread != thread)
        {
            var joined = false;
            try
            {
                joined = thread.Join(800);
            }
            catch
            {
            }

            if (joined)
            {
                try
                {
                    queue.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private bool TryPost(Action action)
    {
        try
        {
            queue.Add(action);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(queue));
        try
        {
            foreach (var work in queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch
                {
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class DispatcherSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            try
            {
                queue.Add(() => callback(state));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Dispatcher is shutting down: still run continuation on ThreadPool
                // so in-flight awaits / SemaphoreSlim releases never hang forever.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        callback(state);
                    }
                    catch
                    {
                    }
                });
            }
        }

        public override void Send(SendOrPostCallback callback, object? state) => callback(state);

        public override SynchronizationContext CreateCopy() => this;
    }
}

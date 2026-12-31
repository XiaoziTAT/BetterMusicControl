using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace BetterMusicControl.Services;

/// <summary>
/// GSMTC session objects are tied to the thread/apartment that created them.
/// Every WinRT operation is marshalled to this dedicated message-loop thread.
/// Asynchronous continuations stay on this thread until all accepted work has
/// finished, including during shutdown.
/// </summary>
internal sealed class WinRtDispatcher : IDisposable
{
    private readonly BlockingCollection<Action> queue = new();
    private readonly object lifecycleGate = new();
    private readonly TaskCompletionSource dispatcherStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private int pendingWork;
    private bool shutdownStarted;
    private bool queueCompleted;
    private Task? shutdownTask;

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
        if (!TryQueueTracked(async () =>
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
        if (!TryQueueTracked(async () =>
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

    /// <summary>
    /// Stops accepting new work, runs the final action on the owner thread,
    /// drains all already-accepted asynchronous operations, then completes when
    /// the owner thread has exited.
    /// </summary>
    public Task ShutdownAsync(Func<Task> finalAction)
    {
        lock (lifecycleGate)
        {
            if (shutdownTask is not null)
            {
                return shutdownTask;
            }

            shutdownStarted = true;
            pendingWork++;
            try
            {
                queue.Add(() => _ = RunTrackedAsync(finalAction));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                pendingWork--;
                CompleteQueueIfIdle();
            }

            shutdownTask = dispatcherStopped.Task;
            return shutdownTask;
        }
    }

    public void Dispose()
    {
        _ = ShutdownAsync(static () => Task.CompletedTask);
    }

    private bool TryQueueTracked(Func<Task> action)
    {
        lock (lifecycleGate)
        {
            if (shutdownStarted || queueCompleted)
            {
                return false;
            }

            pendingWork++;
            try
            {
                queue.Add(() => _ = RunTrackedAsync(action));
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                pendingWork--;
                CompleteQueueIfIdle();
                return false;
            }
        }
    }

    private async Task RunTrackedAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch
        {
        }
        finally
        {
            lock (lifecycleGate)
            {
                pendingWork--;
                CompleteQueueIfIdle();
            }
        }
    }

    private void CompleteQueueIfIdle()
    {
        if (!shutdownStarted || pendingWork != 0 || queueCompleted)
        {
            return;
        }

        queueCompleted = true;
        try
        {
            queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryPostContinuation(Action callback)
    {
        lock (lifecycleGate)
        {
            if (queueCompleted || (shutdownStarted && pendingWork == 0))
            {
                return false;
            }

            try
            {
                queue.Add(callback);
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(this, thread));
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
        finally
        {
            queue.Dispose();
            dispatcherStopped.TrySetResult();
        }
    }

    private sealed class DispatcherSynchronizationContext(WinRtDispatcher owner, Thread ownerThread) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            // A continuation belongs to the WinRT apartment. If its owner has
            // stopped, dropping it is safer than running it on a ThreadPool thread.
            owner.TryPostContinuation(() => callback(state));
        }

        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (Thread.CurrentThread == ownerThread)
            {
                callback(state);
                return;
            }

            Exception? caught = null;
            using var done = new ManualResetEventSlim(false);
            if (!owner.TryPostContinuation(() =>
                {
                    try
                    {
                        callback(state);
                    }
                    catch (Exception exception)
                    {
                        caught = exception;
                    }
                    finally
                    {
                        done.Set();
                    }
                }))
            {
                throw new ObjectDisposedException(nameof(WinRtDispatcher));
            }

            done.Wait();
            if (caught is not null)
            {
                ExceptionDispatchInfo.Capture(caught).Throw();
            }
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}

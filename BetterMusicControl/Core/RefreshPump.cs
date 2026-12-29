namespace BetterMusicControl.Core;

/// <summary>
/// A single-flight refresh loop. A semaphore of capacity one coalesces wake
/// requests: pulses while the callback is running cause exactly one immediate
/// follow-up refresh, never a concurrent one. Pulses while waiting wake the
/// delay early. Interval starts only after a refresh finishes.
/// </summary>
public sealed class RefreshPump
{
    private readonly Func<CancellationToken, Task> refresh;
    private readonly Func<int> intervalMilliseconds;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly CancellationTokenSource stopSource = new();
    private readonly object lifecycleGate = new();
    private Task? loopTask;
    private Task? stopTask;
    private int started;
    private int stopped;
    private int wakeSignaled;
    private int refreshCount;

    public RefreshPump(Func<CancellationToken, Task> refresh, Func<int> intervalMilliseconds)
    {
        this.refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        this.intervalMilliseconds = intervalMilliseconds ?? throw new ArgumentNullException(nameof(intervalMilliseconds));
    }

    public int RefreshCount => Volatile.Read(ref refreshCount);

    public bool IsRunning => loopTask is { IsCompleted: false };

    public void Start()
    {
        lock (lifecycleGate)
        {
            if (Interlocked.Exchange(ref started, 1) != 0)
            {
                throw new InvalidOperationException("The refresh pump has already been started.");
            }

            if (Volatile.Read(ref stopped) != 0)
            {
                return;
            }

            var token = stopSource.Token;
            loopTask = Task.Run(() => RunAsync(token));
        }
    }

    public void Pulse()
    {
        if (Volatile.Read(ref stopped) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref wakeSignaled, 1) != 0)
        {
            return;
        }

        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Cancel()
    {
        try
        {
            stopSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task StopAsync()
    {
        lock (lifecycleGate)
        {
            if (stopTask is not null)
            {
                return stopTask;
            }

            Volatile.Write(ref stopped, 1);
            stopTask = StopCoreAsync(loopTask);
            return stopTask;
        }
    }

    private async Task StopCoreAsync(Task? task)
    {
        Cancel();
        if (task != null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        wake.Dispose();
        stopSource.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Interlocked.Increment(ref refreshCount);

            try
            {
                await refresh(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // A bad refresh must not kill the polling loop. The owner is
                // responsible for publishing an error snapshot.
            }

            var delay = Math.Max(1, intervalMilliseconds());
            try
            {
                await wake.WaitAsync(TimeSpan.FromMilliseconds(delay), token).ConfigureAwait(false);
                Interlocked.Exchange(ref wakeSignaled, 0);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

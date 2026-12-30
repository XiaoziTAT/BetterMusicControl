using BetterMusicControl.Core;

internal static class RefreshCases
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var overlap = false;
        var pump = new RefreshPump(async token =>
        {
            if (Interlocked.Increment(ref inFlight) != 1) overlap = true;
            try
            {
                if (first.TrySetResult()) await release.Task.WaitAsync(token);
                else
                {
                    followUp.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, () => 60000);
        try
        {
            pump.Start();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Parallel.For(0, 1000, _ => pump.Pulse());
            check(!overlap && pump.RefreshCount == 1, "1000 次并发唤醒不会让刷新重叠");
            release.SetResult();
            await followUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await pump.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        pump.Pulse();
        await pump.StopAsync();
        check(inFlight == 0 && !overlap && !pump.IsRunning && pump.RefreshCount == 2,
            "重复唤醒合并为一次刷新，停止后不再响应");
    }
}

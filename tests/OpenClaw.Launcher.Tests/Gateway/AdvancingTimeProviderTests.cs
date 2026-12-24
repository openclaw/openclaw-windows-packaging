namespace OpenClaw.Launcher.Tests.Gateway;

public sealed class AdvancingTimeProviderTests
{
    [Fact]
    public async Task CreateTimerAdvancesTimeAndQueuesTheCallback()
    {
        var clock = new AdvancingTimeProvider(DateTimeOffset.UnixEpoch);
        var dueTime = TimeSpan.FromHours(1);
        var callbackWasInline = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        ITimer timer;
        lock (gate)
        {
            timer = clock.CreateTimer(
                _ => callbackWasInline.TrySetResult(Monitor.IsEntered(gate)),
                null,
                dueTime,
                Timeout.InfiniteTimeSpan);
        }

        using (timer)
        {
            Assert.False(await callbackWasInline.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(DateTimeOffset.UnixEpoch + dueTime, clock.GetUtcNow());
            Assert.Equal(1, clock.WaitCount);
        }
    }
}

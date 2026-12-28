using RemoteSwitcher.Agent.Helper.Capture;

namespace RemoteSwitcher.Live.Tests;

public class CapturePolicyTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    [Fact]
    public void FirstFailure_RetriesDxgiAtOnce()
    {
        var policy = new DxgiFailurePolicy(Retry);
        Assert.Equal(TimeSpan.Zero, policy.RecordFailure(T0));
        Assert.True(policy.CanUseDxgi(T0));
    }

    [Fact]
    public void FailuresInARow_WaitLongerUpToTheCap()
    {
        var policy = new DxgiFailurePolicy(Retry);
        var delays = Enumerable.Range(0, 9).Select(_ => policy.RecordFailure(T0).TotalSeconds).ToArray();
        Assert.Equal(new double[] { 0, 1, 2, 4, 8, 16, 30, 30, 30 }, delays);
        Assert.False(policy.CanUseDxgi(T0.AddSeconds(29)));
        Assert.True(policy.CanUseDxgi(T0.AddSeconds(30)));
    }

    [Fact]
    public void SourceThatWorksOnceThenIsLost_KeepsBackingOff()
    {
        var policy = new DxgiFailurePolicy(Retry);
        var now = T0;
        TimeSpan delay = TimeSpan.Zero;
        for (int i = 0; i < 4; i++)
        {
            now += delay;
            policy.Started(now);
            policy.Captured(now.AddMilliseconds(100)); // one good capture, then lost
            delay = policy.RecordFailure(now.AddMilliseconds(200));
        }
        Assert.Equal(TimeSpan.FromSeconds(4), delay);
    }

    [Fact]
    public void SourceThatRunsAWhile_ForgetsEarlierFailures()
    {
        var policy = new DxgiFailurePolicy(Retry);
        policy.RecordFailure(T0);
        policy.RecordFailure(T0);
        policy.Started(T0.AddSeconds(1));
        policy.Captured(T0.AddSeconds(1) + DxgiFailurePolicy.StableAfter);
        Assert.Equal(TimeSpan.Zero, policy.RecordFailure(T0.AddSeconds(10)));
    }

    [Fact]
    public void Reset_ReenablesDxgi()
    {
        var policy = new DxgiFailurePolicy(Retry);
        policy.RecordFailure(T0);
        policy.RecordFailure(T0);
        policy.Reset();
        Assert.True(policy.CanUseDxgi(T0));
    }

    [Fact]
    public void KeyFrameFlag_IsConsumedOnce_AndALaterRequestSurvives()
    {
        var flag = new KeyFrameFlag(initial: true);
        Assert.True(flag.IsRequested);
        Assert.True(flag.Consume());
        Assert.False(flag.Consume());

        flag.Request();
        Assert.True(flag.IsRequested);
        Assert.True(flag.Consume());
        Assert.False(flag.IsRequested);
    }

    [Fact]
    public void FailureBackoff_GrowsToACapAndForgetsOldFailures()
    {
        var backoff = new FailureBackoff();
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.Next(T0));
        Assert.Equal(TimeSpan.FromMilliseconds(1000), backoff.Next(T0.AddSeconds(1)));
        Assert.Equal(TimeSpan.FromMilliseconds(2000), backoff.Next(T0.AddSeconds(2)));
        Assert.Equal(TimeSpan.FromMilliseconds(4000), backoff.Next(T0.AddSeconds(3)));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), backoff.Next(T0.AddSeconds(4)));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), backoff.Next(T0.AddSeconds(5)));
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.Next(T0.AddMinutes(5)));
    }
}

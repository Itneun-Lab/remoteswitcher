using System;
using System.Threading;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class SingleInstanceGuardTests
{
    private readonly string _name = $"RemoteSwitcher.Tests.{Guid.NewGuid():N}";

    [Fact]
    public void SecondAcquire_WhileTheFirstRuns_IsRefused()
    {
        using var first = SingleInstanceGuard.TryAcquire(_name, () => { });

        Assert.NotNull(first);
        Assert.Null(SingleInstanceGuard.TryAcquire(_name, () => { }));
    }

    [Fact]
    public async Task SecondAcquire_AsksTheFirstToComeForward()
    {
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = SingleInstanceGuard.TryAcquire(_name, () => activated.TrySetResult());

        SingleInstanceGuard.TryAcquire(_name, () => { });

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Acquire_AfterTheFirstEnded_Succeeds()
    {
        SingleInstanceGuard.TryAcquire(_name, () => { })!.Dispose();

        using var next = SingleInstanceGuard.TryAcquire(_name, () => { });

        Assert.NotNull(next);
    }

    [Fact]
    public async Task Acquire_FromAnotherThread_SeesTheSameInstance()
    {
        using var first = SingleInstanceGuard.TryAcquire(_name, () => { });

        var second = await Task.Run(() => SingleInstanceGuard.TryAcquire(_name, () => { }));

        Assert.Null(second);
    }
}

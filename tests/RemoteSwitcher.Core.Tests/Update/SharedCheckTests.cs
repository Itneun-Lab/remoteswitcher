using System.Threading.Tasks;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public class SharedCheckTests
{
    private readonly SharedCheck _check = new();
    private readonly TaskCompletionSource<string> _running = new();

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)] // the timer joins "check now": its failure still has to count
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Run_WhileACheckRuns_JoinsIt(bool first, bool second, bool background)
    {
        var started = _check.Run(first, () => _running.Task);

        var joined = _check.Run(second, () => Task.FromResult("a second check"));

        Assert.Same(started, joined);
        Assert.Equal(background, _check.IsBackground);
    }

    [Fact]
    public async Task Run_AfterTheCheckEnded_StartsOverWithItsOwnCaller()
    {
        var first = _check.Run(true, () => _running.Task);
        _running.SetResult("first");
        await first;

        var second = _check.Run(false, () => Task.FromResult("second"));

        Assert.Equal("second", await second);
        Assert.False(_check.IsBackground);
    }

    [Fact]
    public void Run_TellsTheCheckWhoAskedFromItsFirstLine()
    {
        bool? seen = null;

        _check.Run(true, () =>
        {
            seen = _check.IsBackground;
            return _running.Task;
        });

        Assert.True(seen);
    }
}

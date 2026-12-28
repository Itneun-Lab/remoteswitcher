using RemoteSwitcher.Agent;
using RemoteSwitcher.Agent.Helper;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class HelperHostTests
{
    [Fact]
    public async Task ServeAsync_AMessageThatThrows_IsSkipped_AndThePipeIsStillServed()
    {
        var (server, client) = await FramedConnectionTests.CreatePipePairAsync();
        var service = new FramedConnection(server);
        await using var helper = new FramedConnection(client);
        service.Start();
        var handled = new List<string>();
        var serving = HelperHost.ServeAsync(helper, message =>
        {
            string text = ((ClipboardText)message).Text;
            handled.Add(text);
            if (text == "disposed") throw new ObjectDisposedException("CancellationTokenSource"); // was taken for a closed pipe
            if (text == "other") throw new ArgumentException("boom"); // ended the process
        }, AgentLog.Null, CancellationToken.None);

        service.Send(new ClipboardText("disposed"));
        service.Send(new ClipboardText("other"));
        service.Send(new ClipboardText("after"));
        await service.CloseAsync(); // the pipe closing still ends the loop

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "disposed", "other", "after" }, handled);
    }
}

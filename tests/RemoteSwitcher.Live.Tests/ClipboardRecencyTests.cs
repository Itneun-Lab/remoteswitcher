using RemoteSwitcher.Protocol.Files;

namespace RemoteSwitcher.Live.Tests;

public class ClipboardRecencyTests
{
    [Fact]
    public void RemoteCopyAfterLocalCopy_MakesCtrlVTheRemotePaste()
    {
        var recency = new ClipboardRecency();
        recency.LocalObserved(10, ownWrite: false); // files copied on this PC
        Assert.False(recency.RemoteIsNewer);

        recency.RemoteCopied(10);                   // then cut/copied inside the remote PC
        Assert.True(recency.RemoteIsNewer);

        recency.LocalObserved(11, ownWrite: true);  // the fetched remote files put on this PC's clipboard
        Assert.True(recency.RemoteIsNewer);

        recency.LocalObserved(11, ownWrite: false); // tab re-activated, nothing new copied here
        Assert.True(recency.RemoteIsNewer);
    }

    [Fact]
    public void NewLocalCopy_EvenOfTheSameFiles_WinsAgain()
    {
        var recency = new ClipboardRecency();
        recency.LocalObserved(10, ownWrite: false);
        recency.RemoteCopied(10);

        recency.LocalObserved(12, ownWrite: false); // copied again on this PC (sequence number moved)
        Assert.False(recency.RemoteIsNewer);
    }

    [Fact]
    public void BackgroundRemoteCopy_IsDroppedWhenThisPcCopiedAfterIt()
    {
        var recency = new ClipboardRecency();
        recency.RemoteCopied(20);
        Assert.True(recency.RemoteCopyStillNewest(20));
        Assert.False(recency.RemoteCopyStillNewest(21));
    }
}

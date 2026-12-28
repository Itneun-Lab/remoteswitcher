using RemoteSwitcher.Protocol.Files;

namespace RemoteSwitcher.Live.Tests;

public class TransferBatchTests
{
    [Fact]
    public void TracksTheWholeCopyAndTheCurrentFile()
    {
        var batch = new TransferBatch("copy", 3, 300);
        Assert.Equal(0, batch.CurrentIndex);
        Assert.Equal(0, batch.OverallFraction);

        batch.StartFile("a.txt", 100);
        batch.UpdateFile(50, 100);
        Assert.Equal(1, batch.CurrentIndex);
        Assert.Equal(0.5, batch.CurrentFraction, 3);
        Assert.Equal(50, batch.OverallDone);
        Assert.Equal(50.0 / 300, batch.OverallFraction, 3);

        batch.UpdateFile(100, 100);
        batch.FinishFile();
        Assert.Null(batch.CurrentName);
        Assert.Equal(1, batch.CompletedFiles);
        Assert.Equal(100, batch.OverallDone);

        batch.StartFile("b.txt", 150);
        batch.UpdateFile(150, 150);
        batch.FinishFile();
        batch.StartFile("c.txt", 50);
        Assert.Equal(3, batch.CurrentIndex);
        batch.UpdateFile(50, 50);
        batch.FinishFile();

        Assert.Equal(3, batch.CompletedFiles);
        Assert.Equal(1.0, batch.OverallFraction, 3);
    }

    [Fact]
    public void DownloadSizeArrivesLater()
    {
        var batch = new TransferBatch("copy", 1, 0);
        batch.StartFile("a.bin", -1);
        Assert.Equal(-1, batch.CurrentSize);
        Assert.Equal(0, batch.CurrentFraction);

        batch.UpdateFile(10, 40); // remote PC reported the size
        Assert.Equal(40, batch.CurrentSize);
        Assert.Equal(0.25, batch.CurrentFraction, 3);
        batch.UpdateFile(20, -1); // unknown size keeps the known one
        Assert.Equal(40, batch.CurrentSize);
    }

    [Fact]
    public void EmptyFilesStillMoveTheBar_AndGrownFilesDoNotOverflow()
    {
        var empty = new TransferBatch("copy", 4, 0);
        for (int i = 0; i < 2; i++)
        {
            empty.StartFile($"{i}.txt", 0);
            empty.FinishFile();
        }
        Assert.Equal(0.5, empty.OverallFraction, 3);

        var grown = new TransferBatch("copy", 1, 100);
        grown.StartFile("log.txt", 100);
        grown.UpdateFile(180, 180); // file grew after it was listed
        Assert.Equal(100, grown.OverallDone);
        Assert.Equal(1.0, grown.OverallFraction, 3);
    }
}

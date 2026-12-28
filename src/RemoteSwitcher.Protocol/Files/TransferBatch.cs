using System.Diagnostics;

namespace RemoteSwitcher.Protocol.Files;

/// <summary>
/// Progress of a multi-file copy: the whole batch (files and bytes) plus the file being sent right now.
/// One batch covers the whole copy so the progress panel stays up from the first file to the last.
/// </summary>
public sealed class TransferBatch
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();

    public TransferBatch(string title, int fileCount, long totalBytes)
    {
        Title = title;
        FileCount = Math.Max(0, fileCount);
        TotalBytes = Math.Max(0, totalBytes);
    }

    public string Title { get; }
    public int FileCount { get; }
    public long TotalBytes { get; }

    public int CompletedFiles { get; private set; }
    public long CompletedBytes { get; private set; }

    public string? CurrentName { get; private set; }
    public long CurrentDone { get; private set; }
    /// <summary>-1 while unknown (a download before the remote PC reports the size).</summary>
    public long CurrentSize { get; private set; } = -1;

    /// <summary>1-based number of the file in progress (or the last one finished).</summary>
    public int CurrentIndex => Math.Min(FileCount, CompletedFiles + (CurrentName != null ? 1 : 0));

    public long OverallDone
    {
        get
        {
            long done = CompletedBytes + CurrentDone;
            return TotalBytes > 0 ? Math.Min(done, TotalBytes) : done;
        }
    }

    /// <summary>0..1 by bytes; by file count when everything is empty (many 0-byte files still move the bar).</summary>
    public double OverallFraction
    {
        get
        {
            if (TotalBytes > 0) return Math.Clamp((double)OverallDone / TotalBytes, 0, 1);
            return FileCount > 0 ? Math.Clamp((double)CompletedFiles / FileCount, 0, 1) : 0;
        }
    }

    public double CurrentFraction => CurrentSize > 0 ? Math.Clamp((double)CurrentDone / CurrentSize, 0, 1) : 0;

    /// <summary>Average speed since the batch started; null during the first second (too noisy).</summary>
    public double? BytesPerSecond
    {
        get
        {
            double seconds = _elapsed.Elapsed.TotalSeconds;
            return seconds >= 1 ? OverallDone / seconds : null;
        }
    }

    public void StartFile(string name, long size)
    {
        CurrentName = name;
        CurrentDone = 0;
        CurrentSize = size;
    }

    public void UpdateFile(long done, long size)
    {
        CurrentDone = Math.Max(0, done);
        if (size >= 0) CurrentSize = size;
    }

    public void FinishFile()
    {
        if (CurrentName == null) return;
        CompletedFiles = Math.Min(FileCount, CompletedFiles + 1);
        CompletedBytes += Math.Max(CurrentDone, Math.Max(0, CurrentSize));
        CurrentName = null;
        CurrentDone = 0;
        CurrentSize = -1;
    }
}

namespace RemoteSwitcher.Protocol;

/// <summary>
/// Outgoing payloads ordered by priority (input first, file data last), FIFO within one priority.
/// File senders call <see cref="WaitForFileCapacityAsync"/> so a large upload never buffers whole files in memory.
/// </summary>
public sealed class PrioritySendQueue
{
    public const long FileBacklogLimit = 1024 * 1024;

    private readonly Queue<byte[]>[] _queues;
    private readonly SemaphoreSlim _available = new(0);
    private readonly object _lock = new();
    private long _pendingFileBytes;
    private TaskCompletionSource _fileCapacity = CreateCompleted();
    private bool _completed;

    public PrioritySendQueue()
    {
        int levels = Enum.GetValues<SendPriority>().Length;
        _queues = new Queue<byte[]>[levels];
        for (int i = 0; i < levels; i++) _queues[i] = new Queue<byte[]>();
    }

    public long PendingFileBytes { get { lock (_lock) return _pendingFileBytes; } }

    /// <returns>false when the queue was completed and the payload was dropped.</returns>
    public bool Enqueue(byte[] payload, SendPriority priority)
    {
        lock (_lock)
        {
            if (_completed) return false;
            _queues[(int)priority].Enqueue(payload);
            if (priority == SendPriority.File)
            {
                _pendingFileBytes += payload.Length;
                if (_pendingFileBytes >= FileBacklogLimit && _fileCapacity.Task.IsCompleted)
                {
                    _fileCapacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
        _available.Release();
        return true;
    }

    /// <returns>The next payload, or null once the queue is completed and drained.</returns>
    public async ValueTask<byte[]?> DequeueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                for (int i = 0; i < _queues.Length; i++)
                {
                    if (_queues[i].Count == 0) continue;
                    byte[] payload = _queues[i].Dequeue();
                    if (i == (int)SendPriority.File)
                    {
                        _pendingFileBytes -= payload.Length;
                        if (_pendingFileBytes < FileBacklogLimit) _fileCapacity.TrySetResult();
                    }
                    return payload;
                }

                if (_completed)
                {
                    _available.Release(); // let any other waiter observe completion too
                    return null;
                }
            }
        }
    }

    public Task WaitForFileCapacityAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (_lock) task = _fileCapacity.Task;
        return task.WaitAsync(cancellationToken);
    }

    public void Complete()
    {
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _fileCapacity.TrySetResult();
        }
        _available.Release();
    }

    private static TaskCompletionSource CreateCompleted()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }
}

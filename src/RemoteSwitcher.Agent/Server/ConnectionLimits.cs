namespace RemoteSwitcher.Agent.Server;

/// <summary>
/// Connections that have not signed in yet: at most a few per source and a bounded number in all, so idle or
/// half-open connections cannot pile up (each holds a socket, TLS state and a read buffer until it times out).
/// </summary>
public sealed class HandshakeLimiter
{
    private readonly int _perSource;
    private readonly int _total;
    private readonly Dictionary<string, int> _open = new();
    private readonly object _lock = new();
    private int _count;

    public HandshakeLimiter(int perSource, int total)
    {
        _perSource = perSource;
        _total = total;
    }

    /// <returns>false when the source (or the agent as a whole) already has too many handshakes open.</returns>
    public bool TryEnter(string source)
    {
        lock (_lock)
        {
            if (_count >= _total) return false;
            _open.TryGetValue(source, out int open);
            if (open >= _perSource) return false;
            _open[source] = open + 1;
            _count++;
            return true;
        }
    }

    public void Exit(string source)
    {
        lock (_lock)
        {
            if (!_open.TryGetValue(source, out int open)) return;
            if (open <= 1) _open.Remove(source);
            else _open[source] = open - 1;
            _count--;
        }
    }
}

/// <summary>
/// One sign-in at a time per source; later ones wait their turn. Parallel connections from one address then
/// cannot all pass the lockout check before the first failure is recorded.
/// </summary>
public sealed class KeyedGate
{
    private readonly Dictionary<string, Entry> _gates = new();
    private readonly object _lock = new();

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users;
    }

    public async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_lock)
        {
            if (!_gates.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _gates[key] = entry;
            }
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, entry, entered: false);
            throw;
        }
        return new Turn(this, key, entry);
    }

    private void Leave(string key, Entry entry, bool entered)
    {
        lock (_lock)
        {
            if (entered) entry.Gate.Release();
            if (--entry.Users > 0) return;
            _gates.Remove(key);
        }
        entry.Gate.Dispose();
    }

    private sealed class Turn(KeyedGate owner, string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Leave(key, entry, entered: true);
        }
    }
}

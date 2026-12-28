namespace RemoteSwitcher.Agent.Helper.Capture;

/// <summary>
/// When to try DXGI. A lost duplication (mode change, full-screen app, desktop switch) is routine, so the
/// first failure retries DXGI at once; each further failure in a row waits longer (1 s, 2 s, 4 s … up to
/// the cap) while GDI captures. Failures are forgotten once a DXGI source has run for a while, so a source
/// that works once and is then lost again does not retry in a tight loop.
/// </summary>
public sealed class DxgiFailurePolicy
{
    public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _maxDelay;
    private int _failures;
    private DateTime _nextTry = DateTime.MinValue;
    private DateTime _runningSince = DateTime.MaxValue;

    public DxgiFailurePolicy(TimeSpan maxDelay)
    {
        _maxDelay = maxDelay;
    }

    public bool CanUseDxgi(DateTime utcNow) => utcNow >= _nextTry;

    /// <summary>Creating or using DXGI failed. Returns how long until DXGI is tried again.</summary>
    public TimeSpan RecordFailure(DateTime utcNow)
    {
        _runningSince = DateTime.MaxValue;
        var delay = _failures == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(_failures - 1, 16)), _maxDelay.TotalSeconds));
        _failures++;
        _nextTry = utcNow + delay;
        return delay;
    }

    /// <summary>A DXGI source was created.</summary>
    public void Started(DateTime utcNow) => _runningSince = utcNow;

    /// <summary>A DXGI capture worked; once the source has lasted <see cref="StableAfter"/>, earlier failures are forgotten.</summary>
    public void Captured(DateTime utcNow)
    {
        if (utcNow - _runningSince >= StableAfter) _failures = 0;
    }

    public void Reset()
    {
        _failures = 0;
        _nextTry = DateTime.MinValue;
        _runningSince = DateTime.MaxValue;
    }
}

/// <summary>A key-frame request that can be consumed exactly once, so one arriving mid-frame is not lost.</summary>
public sealed class KeyFrameFlag
{
    private int _requested;

    public KeyFrameFlag(bool initial = false) => _requested = initial ? 1 : 0;

    public void Request() => Volatile.Write(ref _requested, 1);

    public bool IsRequested => Volatile.Read(ref _requested) != 0;

    /// <summary>True once per request.</summary>
    public bool Consume() => Interlocked.Exchange(ref _requested, 0) != 0;
}

/// <summary>Retry delay after repeated loop failures: 500 ms, doubling up to 5 s; forgets old failures.</summary>
public sealed class FailureBackoff
{
    private static readonly TimeSpan Forget = TimeSpan.FromSeconds(30);
    private int _count;
    private DateTime _last = DateTime.MinValue;

    public TimeSpan Next(DateTime utcNow)
    {
        if (utcNow - _last > Forget) _count = 0;
        _last = utcNow;
        int shift = Math.Min(_count++, 4);
        return TimeSpan.FromMilliseconds(Math.Min(500 << shift, 5000));
    }
}

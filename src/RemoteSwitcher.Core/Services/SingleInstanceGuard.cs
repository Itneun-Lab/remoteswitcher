using System;
using System.Threading;

namespace RemoteSwitcher.Core.Services;

/// <summary>
/// One running copy per Windows session. Two copies would each install the keyboard hook and save the host
/// list over each other. A second start asks the running copy to come forward and then exits.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle _registration;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activate, Action onActivateRequested)
    {
        _mutex = mutex;
        _activate = activate;
        _registration = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => onActivateRequested(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <returns>
    /// The guard to keep for the life of the app, or null when another copy runs (it has been asked to come
    /// forward). <paramref name="onActivateRequested"/> runs on a thread-pool thread.
    /// </returns>
    public static SingleInstanceGuard? TryAcquire(string name, Action onActivateRequested)
    {
        // The event exists before the mutex, so a second copy that finds the mutex can always signal it
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Activate");
        // Existence of the named mutex is the test, not its ownership (ownership belongs to one thread)
        var mutex = new Mutex(false, $@"Local\{name}", out bool createdNew);
        if (createdNew) return new SingleInstanceGuard(mutex, activate, onActivateRequested);

        mutex.Dispose();
        activate.Set();
        activate.Dispose();
        return null;
    }

    public void Dispose()
    {
        _registration.Unregister(null);
        _activate.Dispose();
        _mutex.Dispose();
    }
}

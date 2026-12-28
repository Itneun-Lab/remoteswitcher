using System;
using System.Threading;

namespace RemoteSwitcher.Core.Tests.Update;

/// <summary>Holds a named mutex on a thread of its own, as another process would.</summary>
internal sealed class HeldMutex : IDisposable
{
    private readonly ManualResetEventSlim _release = new();
    private readonly Thread _thread;

    public HeldMutex(string name)
    {
        using var held = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            using var mutex = new Mutex(false, name);
            mutex.WaitOne();
            held.Set();
            _release.Wait();
            mutex.ReleaseMutex();
        })
        { IsBackground = true };
        _thread.Start();
        held.Wait();
    }

    public void Dispose()
    {
        _release.Set();
        _thread.Join();
        _release.Dispose();
    }
}

using System;
using System.Threading.Tasks;

namespace RemoteSwitcher.Core.Update;

/// <summary>
/// One update check at a time: whoever asks while one runs gets that one. Used from the UI thread only.
/// </summary>
public sealed class SharedCheck
{
    private Task<string>? _running;

    /// <summary>
    /// The timer asked for the running check, if only by joining one the user started: its failure then counts towards
    /// the longer pause before the next try. Read it when the check ends, not when it starts.
    /// </summary>
    public bool IsBackground { get; private set; }

    public Task<string> Run(bool background, Func<Task<string>> check)
    {
        if (_running is { IsCompleted: false })
        {
            IsBackground |= background;
            return _running;
        }

        // Before the check starts: it may fail before it first waits
        IsBackground = background;
        return _running = check();
    }
}

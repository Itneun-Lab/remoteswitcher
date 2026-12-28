using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Sessions;

/// <summary>What to do with an agent that answered the handshake.</summary>
public enum AgentCheck
{
    /// <summary>Connect to it.</summary>
    Use,

    /// <summary>Older than the agent bundled with this app: send it the update.</summary>
    Update,

    /// <summary>The agent being replaced still answers: its service has not stopped yet, try again later.</summary>
    WaitForRestart,

    /// <summary>The update was sent and the old, incompatible version is still there: install it by hand.</summary>
    UpdateNotApplied,

    /// <summary>A compatible old version was sent the update already and is still there: connect, and say so.</summary>
    UseWithoutUpdate,

    /// <summary>Not older, yet another protocol (newer than this app, or this build has no agent to send).</summary>
    VersionMismatch
}

/// <summary>How one connection attempt of the retry loop ended.</summary>
public enum AttemptOutcome
{
    Connected,

    /// <summary>Not yet (unreachable, still restarting): try again after the interval.</summary>
    Retry,

    /// <summary>The attempt ended the wait itself and showed why (an error retrying cannot fix, a cancelled prompt).</summary>
    Stop
}

public enum LoopEnd { Connected, Stopped, Canceled, GaveUp }

/// <summary>
/// A live tab's connection flow without its screen or network: whether it is waiting to reconnect or updating its
/// remote agent, what to do with the agent that answered, and the retry loop. The tab does the connecting and the
/// showing, and asks this what comes next; every way a wait ends goes through <see cref="End"/>.
/// Not thread-safe: used on the UI thread, and the loop resumes there (no ConfigureAwait(false)).
/// </summary>
public sealed class LiveConnectionFlow
{
    /// <summary>
    /// How long after an update was sent the agent being replaced may still answer: it replies, starts the installer a
    /// second later, and the installer waits up to 20 s for the service to stop (longer while antivirus scans the file).
    /// </summary>
    public static readonly TimeSpan OldAgentGrace = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    public const int MaxAttempts = 120; // every 5 s for 10 minutes

    private readonly Func<long> _clock;
    private CancellationTokenSource? _loop;

    /// <summary>The version being sent the update now.</summary>
    private string? _updatingFrom;

    /// <summary>
    /// Version not sent the update again in this tab; seeing it again means the update did not happen. A compatible
    /// version gets it once, whatever happens to the transfer (refused, a link that drops it every time, cancelled):
    /// it can be used as it is, and the user must not be kept out. An incompatible one cannot, so it is sent the update
    /// again until it takes it.
    /// </summary>
    private string? _notUpdatingAgain;

    /// <summary>Until when the version that took the update may still answer (0: none took one).</summary>
    private long _oldAgentMayAnswerUntil;

    /// <param name="clock">Milliseconds, monotonic (Environment.TickCount64 by default).</param>
    public LiveConnectionFlow(Func<long>? clock = null)
    {
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>A retry loop is running (the cancel button is shown).</summary>
    public bool IsAutoReconnecting { get; private set; }

    /// <summary>From sending the agent its update until the new version answers (through the restart wait).</summary>
    public bool IsUpdatingAgent { get; private set; }

    public SessionActivity Activity =>
        IsUpdatingAgent ? SessionActivity.UpdatingAgent
        : IsAutoReconnecting ? SessionActivity.AutoReconnecting
        : SessionActivity.None;

    /// <summary>
    /// During the restart wait (a retry loop running, inside the grace), the version being replaced: the tab closes a
    /// connection to it before signing in, which would replace any other viewer and start its helper on a service about
    /// to stop. Null otherwise: after the grace it signs in again, to be used as it is or reported as not updated.
    /// </summary>
    public string? OldVersionToSkip => IsAutoReconnecting && _clock() < _oldAgentMayAnswerUntil ? _notUpdatingAgain : null;

    /// <summary>Decides what to do with the agent that answered. <see cref="AgentCheck.Update"/> starts the update.</summary>
    public AgentCheck OnAgentAnswered(string agentVersion, bool olderThanBundled, bool protocolMatches)
    {
        if (olderThanBundled)
        {
            if (_notUpdatingAgain != agentVersion)
            {
                _updatingFrom = agentVersion;
                _oldAgentMayAnswerUntil = 0;
                if (protocolMatches) _notUpdatingAgain = agentVersion;
                IsUpdatingAgent = true;
                return AgentCheck.Update;
            }

            // It took the update, yet still answers. While retrying inside the grace its service has not stopped yet:
            // connecting to it now would only be cut off by the installer, so wait whatever its protocol
            if (OldVersionToSkip == agentVersion) return AgentCheck.WaitForRestart;
            return protocolMatches ? AgentCheck.UseWithoutUpdate : AgentCheck.UpdateNotApplied;
        }

        if (!protocolMatches) return AgentCheck.VersionMismatch;
        _notUpdatingAgain = null;
        _oldAgentMayAnswerUntil = 0;
        return AgentCheck.Use;
    }

    /// <summary>The agent took the update and is restarting as the new version: the restart wait begins.</summary>
    public void UpdateSucceeded()
    {
        _notUpdatingAgain = _updatingFrom;
        _oldAgentMayAnswerUntil = _clock() + (long)OldAgentGrace.TotalMilliseconds;
    }

    /// <summary>
    /// The tab now connects to another PC (host or port edited): what it learned about the agent no longer applies.
    /// A wait already running carries on against the new target.
    /// </summary>
    public void OnTargetChanged()
    {
        _notUpdatingAgain = null;
        _oldAgentMayAnswerUntil = 0;
    }

    /// <summary>Stops the retry loop but not an update: the transfer hands over to the restart wait this way.</summary>
    public void CancelAutoReconnect()
    {
        IsAutoReconnecting = false;
        // Clear the field before cancelling: Cancel runs the loop's continuation inline, and its finally checks _loop
        var loop = _loop;
        if (loop == null) return;
        _loop = null;
        loop.Cancel();
        loop.Dispose();
    }

    /// <summary>
    /// Every way waiting ends: connected, cancelled (button, password prompt), connecting by hand, disconnecting, an
    /// error retrying cannot fix. Call before reporting the new state, so the report carries the new activity.
    /// </summary>
    public void End()
    {
        CancelAutoReconnect();
        IsUpdatingAgent = false;
    }

    /// <summary>
    /// Waits <paramref name="initialDelay"/>, then tries up to <see cref="MaxAttempts"/> times, <see cref="RetryInterval"/>
    /// apart. Replaces a loop already running. A loop that was cancelled or replaced leaves the state alone; giving up
    /// ends the wait. A loop that ends any other way without the tab ending the wait (an attempt that bounced off, or
    /// threw) stops auto-reconnecting, but leaves an update to the connection it belongs to.
    /// </summary>
    /// <param name="attempt">One connection attempt, given its number (from 1).</param>
    public async Task<LoopEnd> RunAutoReconnectAsync(TimeSpan initialDelay, Func<int, Task<AttemptOutcome>> attempt,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        CancelAutoReconnect();
        IsAutoReconnecting = true;
        var loop = new CancellationTokenSource();
        _loop = loop;
        var token = loop.Token;

        try
        {
            if (initialDelay > TimeSpan.Zero) await delay(initialDelay, token);

            for (int number = 1; number <= MaxAttempts; number++)
            {
                if (token.IsCancellationRequested) return LoopEnd.Canceled;
                var outcome = await attempt(number);
                // Connecting ends the wait (and so cancels this loop): it still counts as connected
                if (outcome == AttemptOutcome.Connected) return LoopEnd.Connected;
                if (outcome == AttemptOutcome.Stop) return LoopEnd.Stopped;
                if (token.IsCancellationRequested) return LoopEnd.Canceled;
                // Nothing to wait for after the last attempt (a wait there could end just as the loop is replaced)
                if (number < MaxAttempts) await delay(RetryInterval, token);
            }

            if (_loop != loop) return LoopEnd.Canceled;
            End();
            return LoopEnd.GaveUp;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return LoopEnd.Canceled;
        }
        finally
        {
            if (_loop == loop) CancelAutoReconnect();
        }
    }
}

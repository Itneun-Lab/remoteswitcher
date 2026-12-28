using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Sessions;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Sessions;

public class LiveConnectionFlowTests
{
    private const string Old = "1.3.7", Bundled = "1.3.8";

    private long _now = 1_000_000;
    private readonly List<TimeSpan> _delays = new();

    private LiveConnectionFlow NewFlow() => new(() => _now);

    private void After(TimeSpan time) => _now += (long)time.TotalMilliseconds;

    /// <summary>Waits nothing, so a whole retry loop runs at once; records what it was asked to wait.</summary>
    private Task NoWait(TimeSpan time, CancellationToken token)
    {
        _delays.Add(time);
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>Waits until cancelled, so a loop stays running while the test looks at it.</summary>
    private static Task Forever(TimeSpan _, CancellationToken token) => Task.Delay(Timeout.Infinite, token);

    private static LiveConnectionFlow Updating(LiveConnectionFlow flow)
    {
        Assert.Equal(AgentCheck.Update, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true));
        return flow;
    }

    /// <summary>As the tab does it: the agent took the update, and a retry loop waits for the new version.</summary>
    private static LiveConnectionFlow RestartWait(LiveConnectionFlow flow)
    {
        Updating(flow);
        flow.UpdateSucceeded();
        flow.CancelAutoReconnect();
        _ = flow.RunAutoReconnectAsync(TimeSpan.FromSeconds(15), _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        return flow;
    }

    // ---------------------------------------------------------------- which agent answered

    [Fact]
    public void ACurrentAgent_IsUsed()
    {
        var flow = NewFlow();
        Assert.Equal(AgentCheck.Use, flow.OnAgentAnswered(Bundled, olderThanBundled: false, protocolMatches: true));
        Assert.Equal(SessionActivity.None, flow.Activity);
    }

    [Fact]
    public void AnOlderAgent_IsUpdated_AndTheTabShowsIt()
    {
        var flow = Updating(NewFlow());
        Assert.True(flow.IsUpdatingAgent);
        Assert.Equal(SessionActivity.UpdatingAgent, flow.Activity);
    }

    [Fact]
    public void ACompatibleAgent_IsSentTheUpdateOnce_WhateverHappenedToIt()
    {
        // A transfer that fails every time (refused, a link that drops it, cancelled) must not keep the user out:
        // the next connection uses it as it is
        var flow = Updating(NewFlow());
        flow.End(); // the transfer failed or was cancelled
        Assert.Equal(AgentCheck.UseWithoutUpdate, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true));
    }

    [Fact]
    public void AnIncompatibleAgent_IsSentTheUpdateAgain_UntilItTakesIt()
    {
        // It cannot be used as it is, so trying again loses nothing
        var flow = NewFlow();
        Assert.Equal(AgentCheck.Update, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: false));
        flow.End(); // the transfer failed or was cancelled
        Assert.Equal(AgentCheck.Update, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // connecting to it now would only be cut off when the installer stops its service
    public void WhileTheUpdatedAgentRestarts_TheOldAgentAnswering_MeansWait(bool protocolMatches)
    {
        var flow = RestartWait(NewFlow());
        After(TimeSpan.FromMinutes(1));
        Assert.Equal(AgentCheck.WaitForRestart, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches));
        Assert.Equal(SessionActivity.UpdatingAgent, flow.Activity);
        flow.End();
    }

    [Fact]
    public void AfterTheGrace_AnIncompatibleOldAgent_MeansTheUpdateWasNotApplied()
    {
        var flow = RestartWait(NewFlow());
        After(LiveConnectionFlow.OldAgentGrace + TimeSpan.FromSeconds(1));
        Assert.Equal(AgentCheck.UpdateNotApplied, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: false));
        flow.End();
    }

    [Fact]
    public void AfterTheGrace_ACompatibleOldAgent_IsUsedWithoutTheUpdate()
    {
        var flow = RestartWait(NewFlow());
        After(LiveConnectionFlow.OldAgentGrace + TimeSpan.FromSeconds(1));
        Assert.Equal(AgentCheck.UseWithoutUpdate, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true));
        flow.End();
    }

    [Fact]
    public void AnUpdateThatDidNotTake_IsNotSentAgain_InThisTab()
    {
        // Otherwise every reconnect would send the installer again and wait the whole grace again
        var flow = RestartWait(NewFlow());
        After(LiveConnectionFlow.OldAgentGrace + TimeSpan.FromSeconds(1));
        flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true);
        flow.End(); // connected; later the connection drops and the user connects again
        Assert.Equal(AgentCheck.UseWithoutUpdate, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true));
    }

    [Theory]
    [InlineData(false, AgentCheck.UpdateNotApplied)]
    [InlineData(true, AgentCheck.UseWithoutUpdate)]
    public void AfterTheWaitWasCancelled_ConnectingByHand_DoesNotWaitForTheOldAgent(bool protocolMatches, AgentCheck expected)
    {
        // No loop would try again: the old agent is dealt with at once
        var flow = RestartWait(NewFlow());
        flow.End(); // the cancel button, then connecting by hand
        Assert.Equal(expected, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterTheWaitWasCancelled_AutoReconnectingAgain_StillWaitsForTheOldAgent(bool protocolMatches)
    {
        // The service it took the update for has not stopped yet: retrying later is what the user asked for
        var flow = RestartWait(NewFlow());
        flow.End(); // the cancel button, then the auto-reconnect button
        _ = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        After(TimeSpan.FromSeconds(30));
        Assert.Equal(AgentCheck.WaitForRestart, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches));
        flow.End();
    }

    [Fact]
    public void AnotherPc_IsNotTakenForTheOneThatWasUpdated()
    {
        // The host or port was edited: the next PC may run the same old version without having been sent anything
        var flow = RestartWait(NewFlow());
        flow.OnTargetChanged();
        Assert.Equal(AgentCheck.Update, flow.OnAgentAnswered(Old, olderThanBundled: true, protocolMatches: true));
        flow.End();
    }

    // ---------------------------------------------------------------- closing before signing in

    [Fact]
    public void DuringTheRestartWait_TheOldVersion_IsClosedBeforeSigningIn()
    {
        // Signing in to it would replace any other viewer and start its helper, on a service about to stop
        var flow = RestartWait(NewFlow());
        After(TimeSpan.FromMinutes(1));
        Assert.Equal(Old, flow.OldVersionToSkip);
        flow.End();
    }

    [Fact]
    public void AfterTheGrace_TheOldVersion_SignsInAgain()
    {
        // So it can be used without the update, or reported as not updated
        var flow = RestartWait(NewFlow());
        After(LiveConnectionFlow.OldAgentGrace + TimeSpan.FromSeconds(1));
        Assert.Null(flow.OldVersionToSkip);
        flow.End();
    }

    [Fact]
    public void ConnectingByHand_NeverSkipsAVersion()
    {
        var flow = RestartWait(NewFlow());
        flow.End();
        Assert.Null(flow.OldVersionToSkip);
    }

    [Fact]
    public void AFailedTransfer_SkipsNothing()
    {
        // The agent never took it, so nothing is restarting
        var flow = Updating(NewFlow());
        flow.End();
        _ = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        Assert.Null(flow.OldVersionToSkip);
        flow.End();
    }

    [Fact]
    public void ANewTransfer_DoesNotInheritAnEarlierGrace()
    {
        // 1.3.7 took the update, the user moved the tab to another PC on 1.3.6 whose transfer then failed
        var flow = RestartWait(NewFlow());
        flow.OnTargetChanged();
        Assert.Equal(AgentCheck.Update, flow.OnAgentAnswered("1.3.6", olderThanBundled: true, protocolMatches: true));
        flow.End();
        _ = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        Assert.Null(flow.OldVersionToSkip);
        Assert.Equal(AgentCheck.UseWithoutUpdate, flow.OnAgentAnswered("1.3.6", olderThanBundled: true, protocolMatches: true));
        flow.End();
    }

    [Fact]
    public void TheNewVersionAnswering_IsUsed()
    {
        var flow = Updating(NewFlow());
        flow.UpdateSucceeded();
        Assert.Equal(AgentCheck.Use, flow.OnAgentAnswered(Bundled, olderThanBundled: false, protocolMatches: true));
    }

    [Fact]
    public void AnAgentNotOlder_WithAnotherProtocol_IsAMismatch()
    {
        // Newer than this app, or this build has no agent to send
        var flow = NewFlow();
        Assert.Equal(AgentCheck.VersionMismatch, flow.OnAgentAnswered("1.4.0", olderThanBundled: false, protocolMatches: false));
    }

    // ---------------------------------------------------------------- how waiting ends

    [Fact]
    public async Task End_StopsTheUpdateAndTheAutoReconnect()
    {
        var flow = Updating(NewFlow());
        var loop = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);

        flow.End();

        Assert.False(flow.IsUpdatingAgent);
        Assert.False(flow.IsAutoReconnecting);
        Assert.Equal(SessionActivity.None, flow.Activity);
        Assert.Equal(LoopEnd.Canceled, await loop);
    }

    [Fact]
    public async Task CancelAutoReconnect_KeepsTheUpdate_ForTheRestartWait()
    {
        var flow = Updating(NewFlow());
        var loop = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);

        flow.CancelAutoReconnect();

        Assert.True(flow.IsUpdatingAgent);
        Assert.False(flow.IsAutoReconnecting);
        Assert.Equal(LoopEnd.Canceled, await loop);
    }

    [Fact]
    public async Task CancelAutoReconnect_WhileTheLoopFinishesOnTheSameThread_DoesNotThrow()
    {
        // With no synchronization context, cancelling runs the waiting loop's continuation (and its finally) inline
        await Task.Run(async () =>
        {
            var flow = NewFlow();
            var loop = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), EndsInline);

            flow.CancelAutoReconnect();

            Assert.False(flow.IsAutoReconnecting);
            Assert.Equal(LoopEnd.Canceled, await loop);
        });
    }

    private static Task EndsInline(TimeSpan _, CancellationToken token)
    {
        var done = new TaskCompletionSource();
        token.Register(() => done.TrySetCanceled(token));
        return done.Task;
    }

    // ---------------------------------------------------------------- the retry loop

    [Fact]
    public async Task Loop_ConnectingEndsTheWait_AndStillCountsAsConnected()
    {
        // The tab ends the wait (cancelling this loop) before the attempt returns
        var flow = NewFlow();
        var end = await flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => { flow.End(); return Task.FromResult(AttemptOutcome.Connected); }, NoWait);
        Assert.Equal(LoopEnd.Connected, end);
    }

    [Fact]
    public async Task Loop_RetriesUntilConnected()
    {
        var flow = NewFlow();
        var attempts = new List<int>();

        var end = await flow.RunAutoReconnectAsync(TimeSpan.FromSeconds(15),
            n => { attempts.Add(n); return Task.FromResult(n < 3 ? AttemptOutcome.Retry : AttemptOutcome.Connected); }, NoWait);

        Assert.Equal(LoopEnd.Connected, end);
        Assert.Equal(new[] { 1, 2, 3 }, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(15), LiveConnectionFlow.RetryInterval, LiveConnectionFlow.RetryInterval }, _delays);
    }

    [Fact]
    public async Task Loop_GivesUpAfterTheLastAttempt_AndEndsTheWait()
    {
        var flow = Updating(NewFlow());
        int attempts = 0;

        var end = await flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => { attempts++; return Task.FromResult(AttemptOutcome.Retry); }, NoWait);

        Assert.Equal(LoopEnd.GaveUp, end);
        Assert.Equal(LiveConnectionFlow.MaxAttempts, attempts);
        Assert.Equal(SessionActivity.None, flow.Activity);
        // Nothing to wait for after the last attempt
        Assert.Equal(LiveConnectionFlow.MaxAttempts - 1, _delays.Count);
    }

    [Fact]
    public async Task Loop_ReplacedAroundItsLastAttempt_LeavesTheNewLoopAlone()
    {
        // The user started waiting again just as the old loop was about to give up: giving up must not end the new one
        var flow = NewFlow();
        int attempts = 0;
        var lastWait = new TaskCompletionSource();
        var old = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => { attempts++; return Task.FromResult(AttemptOutcome.Retry); },
            (_, _) => attempts == LiveConnectionFlow.MaxAttempts ? lastWait.Task : Task.CompletedTask);

        var replacement = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        lastWait.SetResult(); // that wait ends normally, after the loop was replaced
        await old;

        Assert.True(flow.IsAutoReconnecting);
        Assert.False(replacement.IsCompleted);
        flow.End();
        Assert.Equal(LoopEnd.Canceled, await replacement);
    }

    [Fact]
    public async Task Loop_EndingWithoutTheTabEndingIt_StopsAutoReconnecting_ButLeavesTheUpdate()
    {
        // An attempt that bounced off (the tab was connecting by hand meanwhile): the update belongs to that connection
        var flow = Updating(NewFlow());

        var end = await flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Stop), NoWait);

        Assert.Equal(LoopEnd.Stopped, end);
        Assert.False(flow.IsAutoReconnecting);
        Assert.True(flow.IsUpdatingAgent);
    }

    [Fact]
    public async Task Loop_WhoseAttemptThrows_StopsAutoReconnecting()
    {
        var flow = NewFlow();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => throw new InvalidOperationException(), NoWait));

        Assert.False(flow.IsAutoReconnecting);
    }

    [Fact]
    public async Task Loop_RunsItsAttemptsOnTheCallersThread()
    {
        // The tab touches its controls in every attempt: the loop must come back to the UI thread after each wait
        using var ui = new SingleThreadContext();
        var threads = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var done = new TaskCompletionSource<LoopEnd>();

        ui.Post(async _ =>
        {
            try
            {
                var end = await NewFlow().RunAutoReconnectAsync(TimeSpan.FromMilliseconds(1), n =>
                {
                    threads.Enqueue(Environment.CurrentManagedThreadId);
                    return Task.Run(() => n < 3 ? AttemptOutcome.Retry : AttemptOutcome.Connected);
                }, (_, token) => Task.Delay(1, token));
                threads.Enqueue(Environment.CurrentManagedThreadId);
                done.SetResult(end);
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }, null);

        Assert.Equal(LoopEnd.Connected, await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(4, threads.Count);
        Assert.All(threads, id => Assert.Equal(ui.ThreadId, id));
    }

    /// <summary>A UI thread stand-in: runs everything posted to it on one thread.</summary>
    private sealed class SingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public SingleThreadContext()
        {
            var thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
            }) { IsBackground = true };
            thread.Start();
            ThreadId = thread.ManagedThreadId;
        }

        public int ThreadId { get; }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Dispose() => _queue.CompleteAdding();
    }

    [Fact]
    public async Task Loop_StopsAtOnce_WhenAnAttemptEndedTheWaitItself()
    {
        // An error retrying cannot fix, or a cancelled password prompt: the attempt already showed why
        var flow = Updating(NewFlow());
        int attempts = 0;

        var end = await flow.RunAutoReconnectAsync(TimeSpan.Zero,
            _ => { attempts++; flow.End(); return Task.FromResult(AttemptOutcome.Stop); }, NoWait);

        Assert.Equal(1, attempts);
        Assert.NotEqual(LoopEnd.GaveUp, end);
        Assert.Equal(SessionActivity.None, flow.Activity);
    }

    [Fact]
    public async Task Loop_CancelledDuringTheFirstWait_TriesNothing()
    {
        var flow = NewFlow();
        int attempts = 0;
        var loop = flow.RunAutoReconnectAsync(TimeSpan.FromSeconds(15), _ => { attempts++; return Task.FromResult(AttemptOutcome.Retry); }, Forever);

        flow.End();

        Assert.Equal(LoopEnd.Canceled, await loop);
        Assert.Equal(0, attempts);
    }

    [Fact]
    public async Task ALoopStartedByASuccessfulUpdate_IsNotEndedByTheLoopItReplaces()
    {
        // The update runs inside an attempt of a running loop and starts the restart wait as a new loop
        var flow = NewFlow();
        Task<LoopEnd>? restartWait = null;

        var first = await flow.RunAutoReconnectAsync(TimeSpan.Zero, _ =>
        {
            Updating(flow);
            flow.UpdateSucceeded();
            flow.CancelAutoReconnect();
            restartWait = flow.RunAutoReconnectAsync(TimeSpan.FromSeconds(15), _ => Task.FromResult(AttemptOutcome.Retry), Forever);
            return Task.FromResult(AttemptOutcome.Stop);
        }, NoWait);

        Assert.Equal(LoopEnd.Stopped, first);
        Assert.True(flow.IsAutoReconnecting);
        Assert.True(flow.IsUpdatingAgent);
        Assert.Equal(SessionActivity.UpdatingAgent, flow.Activity);
        Assert.False(restartWait!.IsCompleted);
        flow.End();
        Assert.Equal(LoopEnd.Canceled, await restartWait);
    }

    [Fact]
    public void Activity_UpdatingOutranksAutoReconnecting()
    {
        var flow = Updating(NewFlow());
        _ = flow.RunAutoReconnectAsync(TimeSpan.Zero, _ => Task.FromResult(AttemptOutcome.Retry), Forever);
        Assert.Equal(SessionActivity.UpdatingAgent, flow.Activity);
        flow.End();
    }
}

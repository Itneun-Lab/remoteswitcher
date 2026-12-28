using RemoteSwitcher.Core.Models;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Models;

public class SessionStatusTests
{
    // ---------------------------------------------------------------- selecting a host with a tab

    [Theory]
    [InlineData(SessionState.Connected)]
    [InlineData(SessionState.Connecting)]
    [InlineData(SessionState.Reconnecting)]
    public void ConnectedOrConnecting_IsInUse(SessionState state)
    {
        Assert.True(new SessionStatus(state, SessionActivity.None).IsInUse);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    public void IdleTab_IsNotInUse_SoSelectingItAsksToConnect(SessionState state)
    {
        Assert.False(new SessionStatus(state, SessionActivity.None).IsInUse);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)] // waiting for the new agent to start
    [InlineData(SessionState.Error)]        // a retry failed while it starts
    [InlineData(SessionState.Connecting)]   // sending the installer, or a retry
    public void UpdatingTheAgent_IsInUse_WhateverTheConnectionState(SessionState state)
    {
        Assert.True(new SessionStatus(state, SessionActivity.UpdatingAgent).IsInUse);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    public void AutoReconnecting_IsInUse_SoSelectingItShowsTheTab(SessionState state)
    {
        Assert.True(new SessionStatus(state, SessionActivity.AutoReconnecting).IsInUse);
    }

    // ---------------------------------------------------------------- connect button and menu

    [Theory]
    [InlineData(SessionState.Connected)]
    [InlineData(SessionState.Connecting)]
    public void ConnectedOrConnecting_IgnoresConnect(SessionState state)
    {
        Assert.True(new SessionStatus(state, SessionActivity.None).IgnoresConnectRequest);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    [InlineData(SessionState.Connecting)]
    public void UpdatingTheAgent_IgnoresConnect_SoTheRestartWaitIsNotCutShort(SessionState state)
    {
        Assert.True(new SessionStatus(state, SessionActivity.UpdatingAgent).IgnoresConnectRequest);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    public void AutoReconnecting_ConnectsNow_WhenAsked(SessionState state)
    {
        // Between retries the button tries at once instead of only showing the tab
        Assert.False(new SessionStatus(state, SessionActivity.AutoReconnecting).IgnoresConnectRequest);
    }

    [Theory]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    public void IdleTab_Connects(SessionState state)
    {
        Assert.False(new SessionStatus(state, SessionActivity.None).IgnoresConnectRequest);
    }

    // ---------------------------------------------------------------- sidebar indicator

    [Theory]
    [InlineData(SessionState.Connecting)]
    [InlineData(SessionState.Disconnected)]
    [InlineData(SessionState.Error)]
    public void UpdatingTheAgent_ShowsUpdating_OverTheConnectionState(SessionState state)
    {
        // While the new agent starts, each retry flips connecting -> error; the sidebar keeps saying "updating"
        Assert.Equal(SessionIndicator.UpdatingAgent, new SessionStatus(state, SessionActivity.UpdatingAgent).Indicator);
    }

    [Theory]
    [InlineData(SessionState.Connected, SessionIndicator.Connected)]
    [InlineData(SessionState.Connecting, SessionIndicator.Connecting)]
    [InlineData(SessionState.Reconnecting, SessionIndicator.Reconnecting)]
    [InlineData(SessionState.Error, SessionIndicator.Error)]
    [InlineData(SessionState.Disconnected, SessionIndicator.None)]
    public void WithoutAnUpdate_ShowsTheConnectionState(SessionState state, SessionIndicator expected)
    {
        Assert.Equal(expected, new SessionStatus(state, SessionActivity.None).Indicator);
    }

    [Theory]
    [InlineData(SessionState.Disconnected, SessionIndicator.None)]
    [InlineData(SessionState.Error, SessionIndicator.Error)]
    public void AutoReconnecting_ShowsTheConnectionState(SessionState state, SessionIndicator expected)
    {
        // Not every session reports when its auto-reconnect starts or stops, so the sidebar does not show it
        Assert.Equal(expected, new SessionStatus(state, SessionActivity.AutoReconnecting).Indicator);
    }

    [Theory]
    [InlineData(SessionIndicator.Connected)]
    [InlineData(SessionIndicator.Connecting)]
    [InlineData(SessionIndicator.Reconnecting)]
    [InlineData(SessionIndicator.UpdatingAgent)]
    public void HostShowingItsSession_SkipsTheServerCheck(SessionIndicator indicator)
    {
        Assert.True(SessionStatus.HidesServerCheck(indicator));
    }

    [Theory]
    [InlineData(SessionIndicator.None)]
    [InlineData(SessionIndicator.Error)]
    public void IdleOrFailedHost_GetsTheServerCheck(SessionIndicator indicator)
    {
        Assert.False(SessionStatus.HidesServerCheck(indicator));
    }
}

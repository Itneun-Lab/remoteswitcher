namespace RemoteSwitcher.Core.Models;

/// <summary>What a session tab is busy with besides its connection state.</summary>
public enum SessionActivity
{
    None,

    /// <summary>Retrying the connection on its own.</summary>
    AutoReconnecting,

    /// <summary>Live: from sending the remote agent its update until the new version answers.</summary>
    UpdatingAgent
}

/// <summary>What the sidebar shows for a host's tab. None leaves the host to the server check.</summary>
public enum SessionIndicator
{
    None,
    Connected,
    Connecting,
    Reconnecting,
    UpdatingAgent,
    Error
}

public readonly record struct SessionStatus(SessionState State, SessionActivity Activity)
{
    /// <summary>
    /// Connected, connecting or busy on its own (updating the agent, auto-reconnecting): selecting the host just
    /// shows its tab, where its progress is, instead of asking to connect.
    /// </summary>
    public bool IsInUse =>
        Activity != SessionActivity.None ||
        State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting;

    /// <summary>
    /// The connect button or menu only shows the tab: it is connected or on its way, or connecting now would cut an
    /// agent update short before the new version is up. Between auto-reconnect retries it connects at once, as asked.
    /// </summary>
    public bool IgnoresConnectRequest =>
        Activity == SessionActivity.UpdatingAgent ||
        State is SessionState.Connected or SessionState.Connecting;

    /// <summary>
    /// An agent update outranks the connection state, which flips between connecting and error on every retry
    /// while the new agent starts. Auto-reconnect is not shown: not every session reports when it starts or stops.
    /// </summary>
    public SessionIndicator Indicator =>
        Activity == SessionActivity.UpdatingAgent
            ? SessionIndicator.UpdatingAgent
            : State switch
            {
                SessionState.Connected => SessionIndicator.Connected,
                SessionState.Connecting => SessionIndicator.Connecting,
                SessionState.Reconnecting => SessionIndicator.Reconnecting,
                SessionState.Error => SessionIndicator.Error,
                _ => SessionIndicator.None
            };

    /// <summary>A host showing its session gets no server check (an old result would cover the session state).</summary>
    public static bool HidesServerCheck(SessionIndicator indicator) =>
        indicator is SessionIndicator.Connected or SessionIndicator.Connecting
            or SessionIndicator.Reconnecting or SessionIndicator.UpdatingAgent;
}

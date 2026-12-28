using System.Windows;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Security;

namespace RemoteSwitcher.App.Controls;

/// <summary>One tab: an RDP session or a live (agent) session. Implementations are WPF elements.</summary>
public interface ISessionHost : IDisposable
{
    HostProfile Profile { get; }

    ConnectionMode Mode { get; }

    SessionState State { get; }

    /// <summary>
    /// What the tab is busy with besides <see cref="State"/>. A change to <see cref="SessionActivity.UpdatingAgent"/>
    /// raises <see cref="StateChanged"/>; other changes may only be seen when read.
    /// </summary>
    SessionActivity Activity { get; }

    /// <summary>Route Windows key combinations to the remote PC (true) or keep them on this PC (false).</summary>
    bool SendWindowsKeysToRemote { get; set; }

    /// <summary>Raised when <see cref="State"/> changes, and when an agent update starts or ends.</summary>
    event Action<ISessionHost, SessionState>? StateChanged;

    /// <summary>The element placed in the session container.</summary>
    FrameworkElement View { get; }

    void UpdateSecurityService(ISecurityService securityService);

    void UpdateProfile(HostProfile updatedProfile);

    void Connect();

    void Disconnect();

    void Activate();

    void Deactivate();
}

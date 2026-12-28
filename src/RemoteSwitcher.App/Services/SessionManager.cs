using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using RemoteSwitcher.App.Controls;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Native.Win32;
using Panel = System.Windows.Controls.Panel;

namespace RemoteSwitcher.App.Services;

public class SessionManager
{
    private readonly Panel _container;
    private ISecurityService _securityService;
    private readonly IHostProfileRepository? _repository;
    private readonly Dictionary<Guid, ISessionHost> _sessions = new();

    public ObservableCollection<ISessionHost> ActiveSessions { get; } = new();
    public ISessionHost? CurrentSession { get; private set; }

    public event Action<ISessionHost?>? ActiveSessionChanged;

    private bool _sendWindowsKeysToRemote = true;

    /// <summary>Takes effect for each session on its next (re)connect.</summary>
    public bool SendWindowsKeysToRemote
    {
        get => _sendWindowsKeysToRemote;
        set
        {
            _sendWindowsKeysToRemote = value;
            foreach (var session in _sessions.Values)
            {
                session.SendWindowsKeysToRemote = value;
            }
        }
    }

    public SessionManager(Panel container, ISecurityService securityService, IHostProfileRepository? repository = null)
    {
        _container = container;
        _securityService = securityService;
        _repository = repository;
    }

    public void UpdateSecurityService(ISecurityService securityService)
    {
        _securityService = securityService;
        foreach (var session in _sessions.Values)
        {
            session.UpdateSecurityService(securityService);
        }
    }

    public void UpdateHostProfile(HostProfile updatedProfile)
    {
        if (_sessions.TryGetValue(updatedProfile.Id, out var session))
        {
            session.UpdateProfile(updatedProfile);
            if (CurrentSession == session)
            {
                ActiveSessionChanged?.Invoke(CurrentSession);
            }
        }
    }

    /// <summary>
    /// After the host list was replaced or merged (import): closes the tabs of hosts that are gone, which the
    /// sidebar can no longer close, and gives the other tabs their host's new profile.
    /// </summary>
    public void SyncWithHosts(IReadOnlyList<HostProfile> hosts)
    {
        var byId = new Dictionary<Guid, HostProfile>();
        foreach (var host in hosts)
        {
            byId[host.Id] = host;
        }

        // Close first, so that closing the current tab cannot switch to one that is about to go too
        foreach (var id in _sessions.Keys.Where(id => !byId.ContainsKey(id)).ToList())
        {
            CloseSession(id);
        }

        foreach (var id in _sessions.Keys.ToList())
        {
            UpdateHostProfile(byId[id]);
        }
    }

    /// <summary>
    /// The tab for a host, created on first use. <paramref name="mode"/> overrides the host's saved connection
    /// mode ("open the other way"); an open tab of the other mode is closed and replaced.
    /// </summary>
    public ISessionHost GetOrCreateSession(HostProfile profile, ConnectionMode? mode = null)
    {
        var wanted = mode ?? profile.Mode;
        if (_sessions.TryGetValue(profile.Id, out var existing))
        {
            if (existing.Mode == wanted) return existing;
            CloseSession(profile.Id);
        }

        ISessionHost session = wanted == ConnectionMode.Live
            ? new LiveSessionHost(profile, _securityService, _repository)
            : new RdpSessionHost(profile, _securityService, _repository);
        session.SendWindowsKeysToRemote = _sendWindowsKeysToRemote;

        var view = session.View;
        view.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
        view.VerticalAlignment = System.Windows.VerticalAlignment.Stretch;
        view.Visibility = Visibility.Collapsed;

        _sessions[profile.Id] = session;
        ActiveSessions.Add(session);
        _container.Children.Add(view);
        return session;
    }

    public ISessionHost? FindSession(Guid profileId) => _sessions.GetValueOrDefault(profileId);

    public void SwitchTo(HostProfile profile, ConnectionMode? mode = null)
    {
        var targetSession = GetOrCreateSession(profile, mode);
        SwitchToSession(targetSession);
    }

    public void SwitchToSession(ISessionHost targetSession)
    {
        if (CurrentSession == targetSession)
        {
            targetSession.Activate();
            return;
        }

        // Deactivate all background sessions (SW_HIDE + Visibility.Collapsed)
        foreach (var session in _sessions.Values)
        {
            if (session != targetSession)
            {
                session.Deactivate();
            }
        }

        // Activate the target session (SW_SHOW + Visibility.Visible)
        CurrentSession = targetSession;
        targetSession.Activate();
        ActiveSessionChanged?.Invoke(CurrentSession);
    }

    public void SwitchNext()
    {
        if (ActiveSessions.Count <= 1 || CurrentSession == null) return;
        int index = ActiveSessions.IndexOf(CurrentSession);
        int nextIndex = (index + 1) % ActiveSessions.Count;
        SwitchToSession(ActiveSessions[nextIndex]);
    }

    public void SwitchPrevious()
    {
        if (ActiveSessions.Count <= 1 || CurrentSession == null) return;
        int index = ActiveSessions.IndexOf(CurrentSession);
        int prevIndex = (index - 1 + ActiveSessions.Count) % ActiveSessions.Count;
        SwitchToSession(ActiveSessions[prevIndex]);
    }

    public void SwitchToIndex(int index)
    {
        if (index >= 0 && index < ActiveSessions.Count)
        {
            SwitchToSession(ActiveSessions[index]);
        }
    }

    public void CloseSession(Guid profileId)
    {
        if (_sessions.TryGetValue(profileId, out var session))
        {
            session.Disconnect();
            session.Dispose();
            _container.Children.Remove(session.View);
            _sessions.Remove(profileId);
            ActiveSessions.Remove(session);

            if (CurrentSession == session)
            {
                var next = ActiveSessions.FirstOrDefault();
                if (next != null)
                {
                    SwitchToSession(next);
                }
                else
                {
                    CurrentSession = null;
                    ActiveSessionChanged?.Invoke(null);
                }
            }

        }
    }
}


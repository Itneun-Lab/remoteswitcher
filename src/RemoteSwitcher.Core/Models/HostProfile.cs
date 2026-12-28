using System;

namespace RemoteSwitcher.Core.Models;

public class HostProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = string.Empty;
    public string EncryptedPassword { get; set; } = string.Empty;
    public string ColorTag { get; set; } = "#2196F3";
    public string Group { get; set; } = "기본";
    public Guid? GroupId { get; set; }
    public int Order { get; set; }  // Position within its group (drag-and-drop order)
    public bool SmartSizing { get; set; } = true;
    public bool ConnectToConsole { get; set; } = false;
    public bool ConnectOnStartup { get; set; } = false;
    public bool RedirectClipboard { get; set; } = true;  // Enables clipboard text/image sharing
    public bool RedirectDrives { get; set; } = false;    // Required for File Copy & Paste over RDP (Default false)

    /// <summary>RDP (new remote session) or Live (the remote PC's own screen through the RemoteSwitcher agent).</summary>
    public ConnectionMode Mode { get; set; } = ConnectionMode.Rdp;

    /// <summary>TCP port of the RemoteSwitcher agent (live mode).</summary>
    public int AgentPort { get; set; } = DefaultAgentPort;

    /// <summary>SHA-256 of the agent certificate seen on the first live connection (trust on first use).</summary>
    public string? AgentCertFingerprint { get; set; }

    /// <summary>Live tab toolbar choices (read mode, quality, ...); null = defaults. Kept when a host is saved without them.</summary>
    public LiveSettings? Live { get; set; }

    /// <summary>The user's own memo about this host; may span several lines.</summary>
    public string Notes { get; set; } = string.Empty;

    public const int DefaultAgentPort = 47321;

    /// <summary>A copy of every setting, with its own <see cref="Live"/>.</summary>
    public HostProfile Clone()
    {
        var copy = (HostProfile)MemberwiseClone();
        copy.Live = Live?.Clone();
        return copy;
    }
}

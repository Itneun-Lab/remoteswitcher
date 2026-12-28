namespace RemoteSwitcher.Protocol;

public static class ProtocolConstants
{
    /// <summary>
    /// Bump whenever a message layout changes; app and agent must match for a live session. A mismatch is
    /// still allowed through Hello/Auth so the app can update the agent (see <see cref="Messages.AgentUpdateBegin"/>).
    /// </summary>
    public const int Version = 5;

    /// <summary>Largest agent installer the agent accepts as an update.</summary>
    public const long MaxAgentUpdateSize = 300L * 1024 * 1024;

    public const int DefaultPort = 47321;

    /// <summary>Upper bound for one message (a 4K keyframe is a few MB at most).</summary>
    public const int MaxMessageSize = 64 * 1024 * 1024;

    public const int FileChunkSize = 64 * 1024;

    /// <summary>Clipboard text larger than this is not synchronized.</summary>
    public const int MaxClipboardChars = 512 * 1024;

    /// <summary>Frames sent but not yet acknowledged; the agent stops capturing at this many.</summary>
    public const int MaxFramesInFlight = 2;

    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>TLS target name; the agent certificate is self-signed and pinned by fingerprint instead.</summary>
    public const string TlsTargetHost = "RemoteSwitcherAgent";
}

using System.Runtime.InteropServices;
using RemoteSwitcher.Agent.Native;

namespace RemoteSwitcher.Agent.Server;

public interface IConsoleSessionInfo
{
    /// <summary>The session attached to the physical console, or 0xFFFFFFFF while switching.</summary>
    uint ActiveConsoleSessionId { get; }

    /// <summary>True when a user session is active over RDP, which locks the physical console on client Windows.</summary>
    bool IsRdpSessionActive();
}

public interface ISasSender
{
    void SendSas();
}

public sealed class WindowsConsoleSessionInfo : IConsoleSessionInfo
{
    private const int WTS_PROTOCOL_TYPE_RDP = 2;

    public uint ActiveConsoleSessionId => AgentNative.WTSGetActiveConsoleSessionId();

    public bool IsRdpSessionActive()
    {
        if (!AgentNative.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr sessions, out int count)) return false;
        try
        {
            int size = Marshal.SizeOf<AgentNative.WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<AgentNative.WTS_SESSION_INFO>(sessions + i * size);
                if (info.State != AgentNative.WTS_CONNECTSTATE_CLASS.Active) continue;
                if (GetProtocolType(info.SessionId) == WTS_PROTOCOL_TYPE_RDP) return true;
            }
            return false;
        }
        finally
        {
            AgentNative.WTSFreeMemory(sessions);
        }
    }

    private static int GetProtocolType(uint sessionId)
    {
        if (!AgentNative.WTSQuerySessionInformation(IntPtr.Zero, sessionId, AgentNative.WTS_INFO_CLASS.WTSClientProtocolType, out IntPtr buffer, out _))
            return -1;
        try { return Marshal.ReadInt16(buffer); }
        finally { AgentNative.WTSFreeMemory(buffer); }
    }
}

/// <summary>Ctrl+Alt+Del through sas.dll; only works from a service with the SoftwareSASGeneration policy set.</summary>
public sealed class WindowsSasSender : ISasSender
{
    public void SendSas() => AgentNative.SendSAS(false);
}

using System.Runtime.InteropServices;
using RemoteSwitcher.Agent.Native;

namespace RemoteSwitcher.Live.Tests;

public class ConsoleSessionInfoTests
{
    [Fact]
    public void WtsEnumerateSessions_NamesAreReadAsUnicode()
    {
        Assert.True(AgentNative.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr sessions, out int count));
        try
        {
            int size = Marshal.SizeOf<AgentNative.WTS_SESSION_INFO>();
            var names = Enumerable.Range(0, count)
                .Select(i => Marshal.PtrToStructure<AgentNative.WTS_SESSION_INFO>(sessions + i * size))
                .ToDictionary(s => s.SessionId, s => s.pWinStationName);

            Assert.Equal("Services", names[0]); // session 0 on every Windows, not translated
        }
        finally
        {
            AgentNative.WTSFreeMemory(sessions);
        }
    }
}

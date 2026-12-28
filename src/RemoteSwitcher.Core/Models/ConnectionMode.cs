namespace RemoteSwitcher.Core.Models;

public enum ConnectionMode
{
    /// <summary>Windows Remote Desktop: a separate remote session.</summary>
    Rdp = 0,

    /// <summary>The remote PC's physical screen, shared through the RemoteSwitcher agent.</summary>
    Live = 1,
}

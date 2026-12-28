using RemoteSwitcher.Agent.Native;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// Keeps the calling thread on the desktop that currently receives input: "Default" normally,
/// "Winlogon" for the sign-in/lock screen and secure UAC prompts. One instance per thread, and the thread
/// must not own windows or hooks (SetThreadDesktop fails otherwise).
/// </summary>
public sealed class DesktopSwitcher : IDisposable
{
    private IntPtr _desktop;

    public string CurrentName { get; private set; } = "Default";

    public bool IsSecureDesktop => !string.Equals(CurrentName, "Default", StringComparison.OrdinalIgnoreCase);

    /// <returns>True when the thread moved to another desktop.</returns>
    public bool Sync()
    {
        IntPtr input = AgentNative.OpenInputDesktop(0, false, AgentNative.DESKTOP_ALL);
        if (input == IntPtr.Zero) return false; // no rights (console mode on the secure desktop): stay where we are

        string name = GetName(input);
        if (_desktop != IntPtr.Zero && string.Equals(name, CurrentName, StringComparison.OrdinalIgnoreCase))
        {
            AgentNative.CloseDesktop(input);
            return false;
        }

        if (!AgentNative.SetThreadDesktop(input))
        {
            AgentNative.CloseDesktop(input);
            return false;
        }

        if (_desktop != IntPtr.Zero) AgentNative.CloseDesktop(_desktop);
        _desktop = input;
        bool changed = !string.Equals(name, CurrentName, StringComparison.OrdinalIgnoreCase);
        CurrentName = name;
        return changed;
    }

    public void Dispose()
    {
        if (_desktop != IntPtr.Zero)
        {
            AgentNative.CloseDesktop(_desktop);
            _desktop = IntPtr.Zero;
        }
    }

    private static string GetName(IntPtr desktop)
    {
        AgentNative.GetUserObjectInformation(desktop, AgentNative.UOI_NAME, null, 0, out int needed);
        if (needed <= 0) return "";
        var buffer = new char[needed / 2 + 1];
        return AgentNative.GetUserObjectInformation(desktop, AgentNative.UOI_NAME, buffer, buffer.Length * 2, out _)
            ? new string(buffer).TrimEnd('\0')
            : "";
    }
}

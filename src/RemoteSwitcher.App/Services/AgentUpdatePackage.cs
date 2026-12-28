using System.Diagnostics;
using System.IO;

namespace RemoteSwitcher.App.Services;

/// <summary>The agent installer shipped in the app's "agent" folder, used to update agents automatically.</summary>
public static class AgentUpdatePackage
{
    public static string InstallerPath => Path.Combine(AgentInstallFolder.Path, "RemoteSwitcherAgent_Setup.exe");

    /// <summary>Version of the bundled installer (its ProductVersion), or null when there is none (e.g. a dev build).</summary>
    public static Version? BundledVersion
    {
        get
        {
            try
            {
                if (!File.Exists(InstallerPath)) return null;
                var info = FileVersionInfo.GetVersionInfo(InstallerPath);
                return Parse(info.ProductVersion) ?? Parse(info.FileVersion);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>This app's own version (Major.Minor.Build).</summary>
    public static string AppVersion =>
        typeof(AgentUpdatePackage).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "?";

    /// <summary>True when the bundled installer is newer than <paramref name="agentVersion"/>.</summary>
    public static bool IsNewerThan(string? agentVersion, out Version bundled)
    {
        bundled = BundledVersion ?? new Version(0, 0, 0);
        var current = Parse(agentVersion);
        return BundledVersion != null && current != null && bundled > current;
    }

    /// <summary>"1.2.1", "1.2.1.0" or "1.2.1+sha" → 1.2.1 (three parts, so 1.2.1 equals 1.2.1.0).</summary>
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string core = text.Split('+', '-', ' ')[0];
        return Version.TryParse(core, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    public static string Format(Version version) => $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
}

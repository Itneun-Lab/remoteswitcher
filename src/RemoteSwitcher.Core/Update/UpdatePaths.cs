using System;
using System.IO;

namespace RemoteSwitcher.Core.Update;

/// <summary>Where the per-user installation and the update files are.</summary>
public static class UpdatePaths
{
    public const string ExeName = "RemoteSwitcher.App.exe";
    public const string ProcessName = "RemoteSwitcher.App";

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Folder => Path.Combine(LocalAppData, "RemoteSwitcher", "updates");
    public static string InstallFolder => Path.Combine(LocalAppData, "Programs", "RemoteSwitcher");
    public static string ResultPath => Path.Combine(Folder, "result.txt");
    public static string InstallLogPath => Path.Combine(Folder, "install.log");
    public static string HelperLogPath => Path.Combine(Folder, "update.log");
    public static string RelaunchMarkerPath => Path.Combine(Folder, "relaunch.flag");

    /// <summary>
    /// Whether this is the copy the per-user MSI installed. Only that one updates itself: any other (a development
    /// build, the old administrator install) would end up with a second copy beside it.
    /// </summary>
    public static bool IsInstalledCopy(string? processPath, string? installFolder = null)
    {
        if (string.IsNullOrEmpty(processPath)) return false;
        try
        {
            var installed = Path.GetFullPath(Path.Combine(installFolder ?? InstallFolder, ExeName));
            return string.Equals(Path.GetFullPath(processPath), installed, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

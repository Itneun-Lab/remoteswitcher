using System.Security.AccessControl;
using System.Security.Principal;

namespace RemoteSwitcher.Live.Tests;

/// <summary>Denies this user listing a folder, for tests of folders that cannot be read.</summary>
internal static class FolderDeny
{
    private static readonly Lazy<bool> s_works = new(Probe);

    /// <summary>
    /// Whether a deny stops this process. It does not when the backup privilege is enabled: .NET opens folders with
    /// backup semantics, so they are read past their ACL. Git Bash enables that privilege for an elevated admin, and
    /// every process it starts (dotnet test included) inherits it.
    /// </summary>
    public static bool Works => s_works.Value;

    /// <summary>Denies listing <paramref name="folder"/> until disposed.</summary>
    public static IDisposable Listing(string folder)
    {
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        return new Undo(() =>
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        });
    }

    private static bool Probe()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rs-deny-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using (Listing(folder))
            {
                try
                {
                    _ = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList();
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// <summary>A fact that needs <see cref="FolderDeny"/> to work: skipped, with the reason, where it cannot.</summary>
public sealed class FactWhenFolderDenyWorksAttribute : FactAttribute
{
    public FactWhenFolderDenyWorksAttribute()
    {
        if (!FolderDeny.Works)
        {
            Skip = "This process reads folders past a deny rule (backup privilege enabled, e.g. run from an elevated Git Bash).";
        }
    }
}

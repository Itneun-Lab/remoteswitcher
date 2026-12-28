using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol.Files;

/// <summary>Expands copied files/folders into a flat list with paths relative to their parent folder.</summary>
public static class ClipboardFileLister
{
    public const int MaxEntries = 20_000;

    /// <returns>
    /// The entries; <c>Truncated</c> only when <see cref="MaxEntries"/> was reached; <c>Skipped</c> the relative
    /// paths of folders that could not be read (no access, offline), left out while the rest is still listed.
    /// </returns>
    public static (List<ClipboardFileEntry> Entries, bool Truncated, IReadOnlyList<string> Skipped) List(IEnumerable<string> paths)
    {
        var entries = new List<ClipboardFileEntry>();
        var skipped = new List<string>();

        foreach (string raw in paths)
        {
            string path = raw.TrimEnd('\\');
            string name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) continue; // a whole drive cannot be copied this way

            if (File.Exists(path))
            {
                entries.Add(new ClipboardFileEntry(name, path, new FileInfo(path).Length, false));
            }
            else if (Directory.Exists(path))
            {
                if (!AddDirectory(path, name, entries, skipped)) return (entries, true, skipped);
            }

            if (entries.Count >= MaxEntries) return (entries, true, skipped);
        }
        return (entries, false, skipped);
    }

    /// <summary>Adds the folder and everything in it.</summary>
    /// <returns>false when <see cref="MaxEntries"/> was reached.</returns>
    private static bool AddDirectory(string directory, string relative, List<ClipboardFileEntry> entries, List<string> skipped)
    {
        List<FileSystemInfo> children;
        try { children = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            skipped.Add(relative);
            return true;
        }

        entries.Add(new ClipboardFileEntry(relative, directory, 0, true));
        foreach (var child in children)
        {
            if (entries.Count >= MaxEntries) return false;
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue; // no junction loops
            string childRelative = relative + "/" + child.Name;
            if (child is DirectoryInfo)
            {
                if (!AddDirectory(child.FullName, childRelative, entries, skipped)) return false;
            }
            else if (child is FileInfo file)
            {
                entries.Add(new ClipboardFileEntry(childRelative, file.FullName, file.Length, false));
            }
        }
        return true;
    }
}

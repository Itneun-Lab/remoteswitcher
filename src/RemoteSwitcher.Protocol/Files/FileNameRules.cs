namespace RemoteSwitcher.Protocol.Files;

public static class FileNameRules
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// True for a plain file name that cannot escape its folder: no separators, no "..", no reserved
    /// device names, no invalid characters, no trailing dot or space.
    /// </summary>
    public static bool IsSafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255) return false;
        if (name is "." or "..") return false;
        if (name.IndexOfAny(InvalidChars) >= 0) return false;
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;

        string stem = name.Split('.')[0];
        return !ReservedNames.Contains(stem);
    }

    /// <summary>
    /// "folder/sub/file.txt" (either slash) where every segment is a safe file name, so the path can never
    /// leave the folder it is combined with.
    /// </summary>
    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        var segments = SplitRelativePath(relativePath);
        return segments.Length is > 0 and <= 64 && segments.All(IsSafeFileName);
    }

    public static string[] SplitRelativePath(string relativePath) => relativePath.Split('/', '\\');

    /// <summary>"a.txt" → "a (1).txt", "a (2).txt", … until <paramref name="exists"/> says the name is free.</summary>
    public static string MakeUnique(string directory, string fileName, Func<string, bool> exists)
    {
        string candidate = Path.Combine(directory, fileName);
        if (!exists(candidate)) return candidate;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        for (int i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!exists(candidate)) return candidate;
        }
        throw new IOException($"Could not find a free file name for {fileName}.");
    }
}

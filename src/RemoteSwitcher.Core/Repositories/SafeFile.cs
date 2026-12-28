using System;
using System.IO;
using System.Threading.Tasks;

namespace RemoteSwitcher.Core.Repositories;

/// <summary>
/// File helpers that never turn a transient or parse failure into silent data loss.
/// </summary>
internal static class SafeFile
{
    private const int ReadAttempts = 5;
    private const int SwapAttempts = 10;
    private const int RetryDelayMs = 100;

    /// <summary>
    /// Reads the file, retrying briefly when it is locked (antivirus, cloud drive, another instance).
    /// Throws <see cref="IOException"/> if it stays unreadable, so callers never mistake it for an empty file.
    /// </summary>
    public static async Task<string> ReadAllTextWithRetryAsync(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(path);
            }
            // Also while the file is briefly missing: another instance is swapping in its new version (callers
            // check that the file exists before reading)
            catch (IOException) when (attempt < ReadAttempts)
            {
                await Task.Delay(RetryDelayMs);
            }
        }
    }

    /// <summary>
    /// Writes via a temp file and swaps it in, so a crash mid-write cannot truncate the real file.
    /// When <paramref name="backupPath"/> is given, the previous version is kept there.
    /// </summary>
    public static async Task WriteAllTextAtomicAsync(string path, string content, string? backupPath = null)
    {
        // A name of its own: another app instance saving at the same moment must not write the same temp file
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        byte[] bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes);
                // On disk before the swap: otherwise a power loss right after it can leave an empty file
                stream.Flush(flushToDisk: true);
            }

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(tempPath, path, backupPath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempPath, path, overwrite: true);
                    }
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < SwapAttempts)
                {
                    // the other instance (or antivirus) has the file open or is swapping it right now
                    await Task.Delay(RetryDelayMs);
                }
            }
        }
        finally
        {
            try { File.Delete(tempPath); } catch { } // gone after a successful swap; left over only on failure
        }
    }

    /// <summary>
    /// Copies an unparseable file aside (path.corrupt-yyyyMMddHHmmss) before it can be overwritten, unless a copy
    /// with the same content is already there.
    /// </summary>
    /// <returns>The copy's path, or null when none could be made.</returns>
    public static string? PreserveCorruptCopy(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            byte[] content = File.ReadAllBytes(fullPath);
            foreach (string existing in Directory.EnumerateFiles(
                         Path.GetDirectoryName(fullPath)!, Path.GetFileName(fullPath) + ".corrupt-*"))
            {
                if (HasContent(existing, content)) return existing;
            }

            string stamped = $"{fullPath}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            string corruptPath = stamped;
            // A different damaged content within the same second still gets its own copy
            for (int n = 2; File.Exists(corruptPath); n++) corruptPath = $"{stamped}-{n}";
            File.Copy(fullPath, corruptPath);
            return corruptPath;
        }
        catch
        {
            // Best effort: failing to preserve must not block loading
            return null;
        }
    }

    private static bool HasContent(string path, byte[] content)
    {
        try
        {
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

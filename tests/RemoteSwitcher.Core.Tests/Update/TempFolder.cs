using System;
using System.IO;
using System.Threading;

namespace RemoteSwitcher.Core.Tests.Update;

/// <summary>A folder of its own under %TEMP%, removed with everything in it.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rs-update-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        // Expands a short (8.3) temp path, so it compares equal to the path a running process reports
        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        // A process that has just ended can hold its file for a moment
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }
}

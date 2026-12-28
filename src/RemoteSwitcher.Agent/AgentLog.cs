using System.Diagnostics;
using System.Text;

namespace RemoteSwitcher.Agent;

/// <summary>Thread-safe append-only log; rolls to "&lt;name&gt;.1" past 1 MB.</summary>
public sealed class AgentLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly object _lock = new();
    private readonly string? _path;
    private readonly string _prefix;

    public AgentLog(string? path, string prefix)
    {
        _path = path;
        _prefix = prefix;
        if (path != null)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); } catch { }
        }
    }

    /// <summary>Logs nowhere but the debugger; used by tests.</summary>
    public static AgentLog Null { get; } = new(null, "test");

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) => Write("ERROR", ex == null ? message : $"{message}: {ex}");

    private void Write(string level, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{_prefix}:{Environment.ProcessId}] {level} {message}";
        Debug.WriteLine(line);
        if (_path == null) return;

        lock (_lock)
        {
            try
            {
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                {
                    File.Move(_path, _path + ".1", overwrite: true);
                }
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never take the agent down (e.g. the helper and service writing at once)
            }
        }
    }
}

public static class AgentPaths
{
    public const string ServiceName = "RemoteSwitcherAgent";

    /// <summary>%ProgramData%\RemoteSwitcherAgent for the service, %LocalAppData%\RemoteSwitcherAgent in console mode.</summary>
    public static string DataDirectory(bool machineWide) => Path.Combine(
        Environment.GetFolderPath(machineWide ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData),
        "RemoteSwitcherAgent");

    public static string LogFile(bool machineWide, string name) => Path.Combine(DataDirectory(machineWide), "logs", name + ".log");
}

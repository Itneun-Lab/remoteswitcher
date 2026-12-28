using System.Diagnostics;
using System.Security.Cryptography;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Server;

/// <summary>Runs a received agent installer. The service runs it silently; it stops and replaces the service.</summary>
public interface IAgentUpdateInstaller
{
    void Install(string installerPath);
}

public sealed class SilentInstaller : IAgentUpdateInstaller
{
    public void Install(string installerPath)
    {
        // A separate process: it outlives this service when the installer stops it
        using var process = Process.Start(new ProcessStartInfo(installerPath, "/S")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath)!,
        });
        // The caller keeps the file locked until this returns
        process?.WaitForExit();
    }
}

/// <summary>
/// Receives an agent installer from an authenticated viewer (AgentUpdateBegin/Chunk/Commit), checks its
/// size and SHA-256, and hands it to <see cref="IAgentUpdateInstaller"/>. Disabled in console mode.
/// </summary>
public sealed class AgentUpdater : IDisposable
{
    private const string InstallerName = "RemoteSwitcherAgent_Setup.exe";

    private readonly IMessageSink _sink;
    private readonly string? _directory;
    private readonly IAgentUpdateInstaller? _installer;
    private readonly AgentLog _log;

    private FileStream? _stream;
    private string? _path;
    private string _version = "";
    private long _expected;
    private long _received;

    public AgentUpdater(IMessageSink sink, string? directory, IAgentUpdateInstaller? installer, AgentLog log)
    {
        _sink = sink;
        _directory = directory;
        _installer = installer;
        _log = log;
    }

    /// <returns>True when the message belonged to the update.</returns>
    public bool Handle(IMessage message)
    {
        switch (message)
        {
            case AgentUpdateBegin begin: Begin(begin); return true;
            case AgentUpdateChunk chunk: Write(chunk); return true;
            case AgentUpdateCommit commit: Commit(commit); return true;
            default: return false;
        }
    }

    public void Dispose() => Abort();

    private void Begin(AgentUpdateBegin begin)
    {
        Abort();
        if (_directory == null || _installer == null)
        {
            _sink.Send(new AgentUpdateStatus(false, "개발(콘솔) 모드로 실행 중인 원격 도구는 자동 업데이트할 수 없습니다."));
            return;
        }
        if (begin.Size <= 0 || begin.Size > ProtocolConstants.MaxAgentUpdateSize)
        {
            _sink.Send(new AgentUpdateStatus(false, "업데이트 파일 크기가 올바르지 않습니다."));
            return;
        }

        try
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, InstallerName);
            _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
            _path = path; // only now ours to delete
            _version = begin.Version;
            _expected = begin.Size;
            _received = 0;
            _log.Info($"Receiving agent update v{begin.Version} ({begin.Size} bytes)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Abort();
            _sink.Send(new AgentUpdateStatus(false, $"업데이트 파일을 저장하지 못했습니다: {ex.Message}"));
        }
    }

    private void Write(AgentUpdateChunk chunk)
    {
        if (_stream == null) return;
        try
        {
            if (_received + chunk.Data.Length > _expected) throw new IOException("받은 데이터가 예고한 크기보다 큽니다.");
            _stream.Write(chunk.Data);
            _received += chunk.Data.Length;
        }
        catch (IOException ex)
        {
            Abort();
            _sink.Send(new AgentUpdateStatus(false, $"업데이트 파일을 저장하지 못했습니다: {ex.Message}"));
        }
    }

    private void Commit(AgentUpdateCommit commit)
    {
        if (_stream == null || _path == null)
        {
            _sink.Send(new AgentUpdateStatus(false, "받은 업데이트가 없습니다."));
            return;
        }

        _stream.Dispose();
        _stream = null;
        string path = _path;

        // What is hashed is what gets run: the file cannot be written, renamed or deleted while this is open
        FileStream? verified = null;
        try
        {
            verified = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            if (_received != _expected || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(verified), commit.Sha256))
            {
                verified.Dispose(); // before the delete
                Abort();
                _sink.Send(new AgentUpdateStatus(false, "업데이트 파일이 손상되었습니다. 다시 시도하세요."));
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            verified?.Dispose();
            Abort();
            _sink.Send(new AgentUpdateStatus(false, $"업데이트 파일을 확인하지 못했습니다: {ex.Message}"));
            return;
        }

        _path = null; // handed to the installer: Dispose must not delete it
        _log.Info($"Installing agent update v{_version}");
        _sink.Send(new AgentUpdateStatus(true, $"원격 도구 v{_version} 설치를 시작합니다."));
        var installer = _installer!;
        _ = Task.Run(async () =>
        {
            using (verified)
            {
                await Task.Delay(1000); // let the status reach the viewer before the service is stopped
                try
                {
                    installer.Install(path);
                }
                catch (Exception ex)
                {
                    _log.Error("Could not start the agent installer", ex);
                }
            }
        });
    }

    private void Abort()
    {
        _stream?.Dispose();
        _stream = null;
        if (_path != null)
        {
            try { File.Delete(_path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        _path = null;
    }
}

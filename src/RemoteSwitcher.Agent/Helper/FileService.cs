using System.Collections.Concurrent;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>Runs file operations as the signed-in console user rather than as SYSTEM.</summary>
public interface IUserContext
{
    /// <exception cref="InvalidOperationException">No user is signed in (message is user-facing).</exception>
    T Run<T>(Func<T> action);

    string GetUploadDirectory();

    /// <summary>Where files pasted from the viewer are kept while they sit on the clipboard (the user's temp folder).</summary>
    string GetClipboardStagingDirectory();

    IReadOnlyList<RemoteFileEntry> GetRoots();
}

/// <summary>
/// The user of a session. As SYSTEM (service mode) it impersonates the session's user token; in console
/// mode it simply runs as the current user.
/// </summary>
public sealed class SessionUserContext : IUserContext
{
    private readonly uint _sessionId;

    public SessionUserContext(uint sessionId)
    {
        _sessionId = sessionId;
    }

    public T Run<T>(Func<T> action)
    {
        using var token = AcquireToken();
        return token == null ? action() : WindowsIdentity.RunImpersonated(token, action);
    }

    public string GetUploadDirectory()
    {
        using var token = AcquireToken();
        string downloads = AgentNative.GetKnownFolder(AgentNative.FOLDERID_Downloads, token?.DangerousGetHandle() ?? IntPtr.Zero)
            ?? throw new InvalidOperationException("원격 PC 사용자의 다운로드 폴더를 찾을 수 없습니다.");
        return Path.Combine(downloads, "RemoteSwitcher");
    }

    public string GetClipboardStagingDirectory()
    {
        using var token = AcquireToken();
        string local = AgentNative.GetKnownFolder(AgentNative.FOLDERID_LocalAppData, token?.DangerousGetHandle() ?? IntPtr.Zero)
            ?? throw new InvalidOperationException("원격 PC 사용자의 임시 폴더를 찾을 수 없습니다.");
        return Path.Combine(local, "Temp", "RemoteSwitcher", "Clipboard");
    }

    public IReadOnlyList<RemoteFileEntry> GetRoots()
    {
        using var token = AcquireToken();
        IntPtr handle = token?.DangerousGetHandle() ?? IntPtr.Zero;
        var roots = new List<RemoteFileEntry>();
        void Add(string name, Guid folder)
        {
            string? path = AgentNative.GetKnownFolder(folder, handle);
            if (path != null) roots.Add(new RemoteFileEntry(name, path, true, 0, DateTime.MinValue));
        }

        Add("바탕 화면", AgentNative.FOLDERID_Desktop);
        Add("문서", AgentNative.FOLDERID_Documents);
        Add("다운로드", AgentNative.FOLDERID_Downloads);
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
            {
                roots.Add(new RemoteFileEntry(drive.Name, drive.RootDirectory.FullName, true, 0, DateTime.MinValue));
            }
        }
        return roots;
    }

    private SafeAccessTokenHandle? AcquireToken()
    {
        using var self = WindowsIdentity.GetCurrent();
        if (!self.IsSystem) return null;

        if (!AgentNative.WTSQueryUserToken(_sessionId, out var token))
            throw new InvalidOperationException("원격 PC에 로그인한 사용자가 없어 파일을 주고받을 수 없습니다.");
        return token;
    }
}

/// <summary>Uploads (viewer → this PC), downloads (this PC → viewer) and folder listings.</summary>
public sealed class FileService : IDisposable
{
    private sealed class Upload
    {
        public required FileStream Stream { get; init; }
        public required string TempPath { get; init; }
        public required string FinalPath { get; set; }
        public required long ExpectedSize { get; init; }
        public long Received { get; set; }

        /// <summary>Clipboard items keep their exact name inside their own batch folder.</summary>
        public bool KeepExactName { get; init; }
    }

    private static readonly TimeSpan StagingLifetime = TimeSpan.FromDays(1);

    // A folder listing is one message: far inside the message size limit, or the service drops the helper
    internal const int MaxListedEntries = 20_000;
    internal const int MaxListedBytes = 8 * 1024 * 1024;

    private readonly IMessageSink _sink;
    private readonly IUserContext _user;
    private readonly AgentLog _log;
    private readonly Dictionary<Guid, Upload> _uploads = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _downloads = new();
    private readonly Dictionary<Guid, string> _clipboardBatches = new();
    private readonly Func<IReadOnlyList<string>, bool> _setClipboardFiles;
    private bool _stagingCleaned;

    /// <param name="setClipboardFiles">Puts paths on this PC's clipboard as copied files; false on failure.</param>
    public FileService(IMessageSink sink, IUserContext user, AgentLog log, Func<IReadOnlyList<string>, bool>? setClipboardFiles = null)
    {
        _sink = sink;
        _user = user;
        _log = log;
        _setClipboardFiles = setClipboardFiles ?? (_ => false);
    }

    /// <returns>True when the message was a file message.</returns>
    public bool Handle(IMessage message)
    {
        switch (message)
        {
            case FileOffer offer: StartUpload(offer); return true;
            case FileChunk chunk: WriteChunk(chunk); return true;
            case FileComplete complete: FinishUpload(complete.TransferId); return true;
            case FileCancel cancel: Cancel(cancel.TransferId); return true;
            case FileDownloadRequest request: StartDownload(request); return true;
            case DirListRequest list: _ = Task.Run(() => ListDirectory(list.Path)); return true;
            case ClipboardUploadEntry entry: StartClipboardEntry(entry); return true;
            case ClipboardUploadCommit commit: CommitClipboard(commit); return true;
            default: return false;
        }
    }

    public void Dispose()
    {
        foreach (var id in _uploads.Keys.ToArray()) AbortUpload(id);
        foreach (var cts in _downloads.Values) CancelDownload(cts);
    }

    private void StartUpload(FileOffer offer)
    {
        if (!FileNameRules.IsSafeFileName(offer.FileName) || offer.Size < 0)
        {
            _sink.Send(new FileAccept(offer.TransferId, false, null, "허용되지 않는 파일 이름입니다."));
            return;
        }

        try
        {
            // Resolved before impersonating: looking up the user's token needs the service's own privileges
            string directory = _user.GetUploadDirectory();
            var upload = _user.Run(() =>
            {
                Directory.CreateDirectory(directory);
                string finalPath = FileNameRules.MakeUnique(directory, offer.FileName, File.Exists);
                string tempPath = FileNameRules.MakeUnique(directory, Path.GetFileName(finalPath) + ".part", File.Exists);
                var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                return new Upload { Stream = stream, TempPath = tempPath, FinalPath = finalPath, ExpectedSize = offer.Size };
            });

            _uploads[offer.TransferId] = upload;
            _sink.Send(new FileAccept(offer.TransferId, true, upload.FinalPath, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Warn($"Upload {offer.FileName} refused: {ex.Message}");
            _sink.Send(new FileAccept(offer.TransferId, false, null, ex.Message));
        }
    }

    private void WriteChunk(FileChunk chunk)
    {
        if (!_uploads.TryGetValue(chunk.TransferId, out var upload)) return; // cancelled meanwhile

        try
        {
            if (upload.Received + chunk.Data.Length > upload.ExpectedSize)
                throw new IOException("받은 데이터가 파일 크기보다 큽니다.");
            upload.Stream.Write(chunk.Data);
            upload.Received += chunk.Data.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AbortUpload(chunk.TransferId);
            _sink.Send(new FileCancel(chunk.TransferId, $"원격 PC에 저장하지 못했습니다: {ex.Message}"));
        }
    }

    private void FinishUpload(Guid id)
    {
        if (!_uploads.Remove(id, out var upload)) return;

        try
        {
            upload.Stream.Dispose();
            if (upload.Received != upload.ExpectedSize)
                throw new IOException("파일 전송이 완료되기 전에 끝났습니다.");

            upload.FinalPath = _user.Run(() =>
            {
                string directory = Path.GetDirectoryName(upload.FinalPath)!;
                string finalPath = upload.KeepExactName
                    ? upload.FinalPath
                    : FileNameRules.MakeUnique(directory, Path.GetFileName(upload.FinalPath), File.Exists);
                File.Move(upload.TempPath, finalPath, overwrite: upload.KeepExactName);
                return finalPath;
            });
            _log.Info($"Received {upload.FinalPath} ({upload.Received} bytes)");
            _sink.Send(new FileComplete(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            TryDelete(upload.TempPath);
            _sink.Send(new FileCancel(id, $"원격 PC에 저장하지 못했습니다: {ex.Message}"));
        }
    }

    // ------------------------------------------------------------------ clipboard batches

    private void StartClipboardEntry(ClipboardUploadEntry entry)
    {
        if (!FileNameRules.IsSafeRelativePath(entry.RelativePath) || entry.Size < 0)
        {
            _sink.Send(new FileAccept(entry.TransferId, false, null, "허용되지 않는 파일 이름입니다."));
            return;
        }

        try
        {
            string batchDirectory = GetOrCreateBatchDirectory(entry.BatchId);
            string target = Path.Combine(new[] { batchDirectory }.Concat(FileNameRules.SplitRelativePath(entry.RelativePath)).ToArray());

            if (entry.IsDirectory)
            {
                _user.Run(() => Directory.CreateDirectory(target));
                _sink.Send(new FileAccept(entry.TransferId, true, target, null));
                return;
            }

            var upload = _user.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string tempPath = target + ".part";
                var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                return new Upload { Stream = stream, TempPath = tempPath, FinalPath = target, ExpectedSize = entry.Size, KeepExactName = true };
            });
            _uploads[entry.TransferId] = upload;
            _sink.Send(new FileAccept(entry.TransferId, true, target, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Warn($"Clipboard item {entry.RelativePath} refused: {ex.Message}");
            _sink.Send(new FileAccept(entry.TransferId, false, null, ex.Message));
        }
    }

    private void CommitClipboard(ClipboardUploadCommit commit)
    {
        if (!_clipboardBatches.TryGetValue(commit.BatchId, out var batchDirectory))
        {
            // e.g. the helper restarted since the upload: the viewer uploads again
            _sink.Send(new ClipboardUploadDone(commit.BatchId, false, "missing"));
            return;
        }

        var paths = new List<string>();
        foreach (var name in commit.TopLevelNames)
        {
            string path = Path.Combine(batchDirectory, name);
            if (!FileNameRules.IsSafeFileName(name) || !_user.Run(() => File.Exists(path) || Directory.Exists(path)))
            {
                _sink.Send(new ClipboardUploadDone(commit.BatchId, false, "missing"));
                return;
            }
            paths.Add(path);
        }

        bool ok = _setClipboardFiles(paths);
        _log.Info($"Clipboard batch {commit.BatchId:N}: {(ok ? "placed" : "FAILED to place")} {paths.Count} item(s) on the clipboard: {string.Join(", ", paths)}");
        _sink.Send(new ClipboardUploadDone(commit.BatchId, ok, ok ? null : "원격 PC의 클립보드에 파일을 넣지 못했습니다."));
    }

    private string GetOrCreateBatchDirectory(Guid batchId)
    {
        if (_clipboardBatches.TryGetValue(batchId, out var existing)) return existing;

        string root = _user.GetClipboardStagingDirectory();
        string directory = Path.Combine(root, batchId.ToString("N"));
        _user.Run(() => Directory.CreateDirectory(directory));
        _clipboardBatches[batchId] = directory;

        if (!_stagingCleaned)
        {
            _stagingCleaned = true;
            CleanOldBatches(root, keep: directory);
        }
        return directory;
    }

    /// <summary>Pasted files only need to live until they are pasted; drop batches older than a day.</summary>
    private void CleanOldBatches(string root, string keep)
    {
        try
        {
            _user.Run(() =>
            {
                foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                {
                    if (string.Equals(dir.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    if (DateTime.UtcNow - dir.CreationTimeUtc < StagingLifetime) continue;
                    try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Warn($"Could not clean the clipboard staging folder: {ex.Message}");
        }
    }

    private void Cancel(Guid id)
    {
        AbortUpload(id);
        if (_downloads.TryRemove(id, out var cts)) CancelDownload(cts);
    }

    private static void CancelDownload(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { } // it has just finished
    }

    private void AbortUpload(Guid id)
    {
        if (!_uploads.Remove(id, out var upload)) return;
        try { upload.Stream.Dispose(); }
        catch (IOException ex) { _log.Warn($"Closing {upload.TempPath}: {ex.Message}"); } // e.g. flushing to a full disk
        TryDelete(upload.TempPath);
    }

    private void TryDelete(string path)
    {
        try { _user.Run(() => { File.Delete(path); return true; }); }
        catch (Exception ex) { _log.Warn($"Could not delete {path}: {ex.Message}"); }
    }

    private void StartDownload(FileDownloadRequest request)
    {
        var cts = new CancellationTokenSource();
        _downloads[request.TransferId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var stream = _user.Run(() =>
                    new FileStream(request.RemotePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous));

                _sink.Send(new FileOffer(request.TransferId, Path.GetFileName(request.RemotePath), stream.Length));
                var buffer = new byte[ProtocolConstants.FileChunkSize];
                while (true)
                {
                    int read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    await _sink.WaitForFileCapacityAsync(cts.Token).ConfigureAwait(false);
                    _sink.Send(new FileChunk(request.TransferId, buffer[..read]));
                }
                _sink.Send(new FileComplete(request.TransferId));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _sink.Send(new FileCancel(request.TransferId, $"원격 파일을 읽지 못했습니다: {ex.Message}"));
            }
            finally
            {
                _downloads.TryRemove(request.TransferId, out _);
                cts.Dispose();
            }
        });
    }

    /// <summary>The entries that fit in one reply; the rest of a huge folder is not even read.</summary>
    internal static (List<RemoteFileEntry> Entries, bool Truncated) TakeForOneReply(IEnumerable<RemoteFileEntry> entries)
    {
        var taken = new List<RemoteFileEntry>();
        long bytes = 0;
        foreach (var entry in entries)
        {
            // Two strings with their length prefixes, the folder flag, size and time
            bytes += Encoding.UTF8.GetByteCount(entry.Name) + Encoding.UTF8.GetByteCount(entry.FullPath) + 5 + 5 + 1 + 8 + 8;
            if (taken.Count >= MaxListedEntries || bytes > MaxListedBytes) return (taken, true);
            taken.Add(entry);
        }
        return (taken, false);
    }

    private void ListDirectory(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path))
            {
                _sink.Send(new DirListReply("", _user.GetRoots(), null));
                return;
            }

            var (entries, truncated) = _user.Run(() =>
            {
                var directory = new DirectoryInfo(path);
                var hidden = FileAttributes.Hidden | FileAttributes.System;
                return TakeForOneReply(directory.EnumerateFileSystemInfos()
                    .Where(i => (i.Attributes & hidden) == 0)
                    .Select(i => new RemoteFileEntry(i.Name, i.FullName, i is DirectoryInfo, i is FileInfo f ? f.Length : 0, i.LastWriteTimeUtc)));
            });
            var sorted = entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            _sink.Send(new DirListReply(path, sorted, truncated ? $"항목이 너무 많아 {sorted.Count:N0}개만 표시합니다." : null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Security.SecurityException)
        {
            _sink.Send(new DirListReply(path, Array.Empty<RemoteFileEntry>(), ex is UnauthorizedAccessException ? "이 폴더에 접근할 권한이 없습니다." : ex.Message));
        }
    }
}

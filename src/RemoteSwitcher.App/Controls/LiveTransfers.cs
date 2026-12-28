using System.IO;
using System.Threading.Channels;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// File transfers of one live tab, one at a time (later requests wait their turn). All members are used on
/// the UI thread; incoming file messages are routed here with <see cref="Handle"/>.
/// A multi-file copy runs inside <see cref="BeginBatch"/> so progress covers the whole copy, not one file.
/// </summary>
public sealed class LiveTransfers
{
    public sealed record Result(bool Success, string? RemotePath, string? Error)
    {
        public static Result Ok(string? remotePath = null) => new(true, remotePath, null);
        public static Result Fail(string error) => new(false, null, error);
    }

    private sealed class Active
    {
        public required Guid Id { get; init; }
        public TaskCompletionSource<FileAccept> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // downloads: chunks arrive on the UI thread and are written by a background task in order
        public Channel<byte[]>? Writes { get; set; }
        public Task<string?>? Writer { get; set; }
        public long Received { get; set; }
        public long Size { get; set; } = -1;
    }

    /// <summary>Writes the queued chunks to <paramref name="stream"/>; returns the error, or null.</summary>
    private static async Task<string?> WriteChunksAsync(ChannelReader<byte[]> chunks, FileStream stream)
    {
        try
        {
            await foreach (var data in chunks.ReadAllAsync().ConfigureAwait(false))
            {
                await stream.WriteAsync(data).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"저장하지 못했습니다: {ex.Message}";
        }
    }

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private readonly Func<AgentClient?> _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Active? _active;
    private int _pending;
    private TransferBatch? _batch;
    private TransferBatch? _implicitBatch;
    private DateTime _lastReport;

    public LiveTransfers(Func<AgentClient?> client)
    {
        _client = client;
    }

    /// <summary>Progress of the running copy (throttled); null when nothing is being copied any more.</summary>
    public event Action<TransferBatch?>? ProgressChanged;

    public bool IsBusy => _pending > 0 || _batch != null;

    /// <summary>
    /// Groups the transfers until disposed: one progress panel from the first file to the last, showing the
    /// whole copy and the current file. Transfers outside a batch count as a batch of one file.
    /// </summary>
    public IDisposable BeginBatch(string title, int fileCount, long totalBytes)
    {
        var batch = new TransferBatch(title, fileCount, totalBytes);
        _batch = batch;
        Publish(force: true);
        return new BatchScope(this, batch);
    }

    private sealed class BatchScope(LiveTransfers owner, TransferBatch batch) : IDisposable
    {
        public void Dispose()
        {
            if (owner._batch != batch) return;
            owner._batch = null;
            if (owner._pending == 0) owner.ProgressChanged?.Invoke(null);
        }
    }

    private TransferBatch CurrentBatch => _batch ?? _implicitBatch!;

    /// <summary>Sends one local file. <paramref name="offer"/> builds the opening message from the transfer id.</summary>
    public async Task<Result> UploadAsync(string localPath, Func<Guid, IMessage> offer, string name, CancellationToken ct)
    {
        return await RunExclusiveAsync(async () =>
        {
            var client = _client() ?? throw new IOException("원격 도구에 연결되어 있지 않습니다.");
            var active = new Active { Id = Guid.NewGuid() };
            _active = active;
            try
            {
                await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
                long size = stream.Length;
                StartFile(name, size, "보내는 중");

                client.Send(offer(active.Id));
                var accept = await active.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                if (!accept.Accepted) return Result.Fail(accept.Error ?? "원격 PC가 파일을 받지 않았습니다.");

                var buffer = new byte[ProtocolConstants.FileChunkSize];
                long sent = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    await client.WaitForFileCapacityAsync(ct);
                    // The remote can give up at any time (disk full, ...): the rest would only be thrown away
                    if (active.Finished.Task.IsCompleted) break;
                    client.Send(new FileChunk(active.Id, buffer[..read]));
                    sent += read;
                    UpdateFile(sent, size);
                }
                if (!active.Finished.Task.IsCompleted) client.Send(new FileComplete(active.Id));

                string? error = await active.Finished.Task.WaitAsync(TimeSpan.FromMinutes(2), ct);
                if (error != null) return Result.Fail(error);
                FinishFile();
                return Result.Ok(accept.SavedPath);
            }
            catch (OperationCanceledException)
            {
                _client()?.Send(new FileCancel(active.Id, "cancelled"));
                throw;
            }
            catch (TimeoutException)
            {
                _client()?.Send(new FileCancel(active.Id, "timeout"));
                return Result.Fail("원격 PC가 응답하지 않아 전송을 중단했습니다.");
            }
            finally
            {
                _active = null;
            }
        });
    }

    /// <summary>Creates a folder of a clipboard batch on the remote PC (no data, just the accept).</summary>
    public async Task<Result> CreateRemoteDirectoryAsync(Guid batchId, string relativePath, CancellationToken ct)
    {
        return await RunExclusiveAsync(async () =>
        {
            var client = _client() ?? throw new IOException("원격 도구에 연결되어 있지 않습니다.");
            var active = new Active { Id = Guid.NewGuid() };
            _active = active;
            try
            {
                client.Send(new ClipboardUploadEntry(batchId, active.Id, relativePath, 0, true));
                var accept = await active.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                return accept.Accepted ? Result.Ok(accept.SavedPath) : Result.Fail(accept.Error ?? "폴더를 만들지 못했습니다.");
            }
            catch (TimeoutException)
            {
                return Result.Fail("원격 PC가 응답하지 않습니다.");
            }
            finally
            {
                _active = null;
            }
        });
    }

    /// <summary>Receives one remote file into <paramref name="localTarget"/> (written to a .part file first).</summary>
    public async Task<Result> DownloadAsync(string remotePath, string localTarget, string name, long expectedSize, CancellationToken ct)
    {
        return await RunExclusiveAsync(async () =>
        {
            var client = _client() ?? throw new IOException("원격 도구에 연결되어 있지 않습니다.");
            string directory = Path.GetDirectoryName(localTarget)!;
            Directory.CreateDirectory(directory);
            string temp = FileNameRules.MakeUnique(directory, Path.GetFileName(localTarget) + ".part", File.Exists);
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            var writes = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            var active = new Active
            {
                Id = Guid.NewGuid(),
                Writes = writes,
                Writer = Task.Run(() => WriteChunksAsync(writes.Reader, stream)),
            };
            _active = active;
            // A write error ends the transfer right away instead of at FileComplete
            _ = active.Writer.ContinueWith(t =>
            {
                if (t.Result is { } writeError && active.Finished.TrySetResult(writeError))
                {
                    _client()?.Send(new FileCancel(active.Id, "write error"));
                }
            }, TaskScheduler.Default);
            string? error;
            try
            {
                StartFile(name, expectedSize, "받는 중");
                client.Send(new FileDownloadRequest(active.Id, remotePath));
                error = await active.Finished.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _client()?.Send(new FileCancel(active.Id, "cancelled"));
                error = "cancelled";
                throw;
            }
            finally
            {
                _active = null;
                writes.Writer.TryComplete();
                await active.Writer.ConfigureAwait(true); // never errors: it returns the error
                await stream.DisposeAsync().ConfigureAwait(true);
                if (!active.Finished.Task.IsCompletedSuccessfully || active.Finished.Task.Result != null)
                {
                    TryDelete(temp);
                }
            }

            if (error != null)
            {
                TryDelete(temp);
                return Result.Fail(error);
            }

            File.Move(temp, localTarget, overwrite: true);
            FinishFile();
            return Result.Ok();
        });
    }

    /// <summary>Routes FileAccept/FileOffer/FileChunk/FileComplete/FileCancel of the running transfer.</summary>
    public bool Handle(IMessage message)
    {
        var active = _active;
        switch (message)
        {
            case FileAccept accept:
                if (active?.Id == accept.TransferId) active.Accepted.TrySetResult(accept);
                return true;

            case FileOffer offer:
                if (active?.Id == offer.TransferId)
                {
                    active.Size = offer.Size;
                    UpdateFile(active.Received, offer.Size);
                }
                return true;

            case FileChunk chunk:
                if (active?.Id == chunk.TransferId && active.Writes != null && active.Writes.Writer.TryWrite(chunk.Data))
                {
                    active.Received += chunk.Data.Length;
                    UpdateFile(active.Received, active.Size);
                }
                return true;

            case FileComplete complete:
                if (active?.Id == complete.TransferId)
                {
                    if (active.Writes == null)
                    {
                        active.Finished.TrySetResult(null);
                    }
                    else
                    {
                        // done once everything received is on disk
                        active.Writes.Writer.TryComplete();
                        _ = active.Writer!.ContinueWith(t => active.Finished.TrySetResult(t.Result), TaskScheduler.Default);
                    }
                }
                return true;

            case FileCancel cancel:
                if (active?.Id == cancel.TransferId)
                {
                    active.Accepted.TrySetResult(new FileAccept(active.Id, false, null, cancel.Reason));
                    active.Finished.TrySetResult(cancel.Reason);
                }
                return true;

            default:
                return false;
        }
    }

    /// <summary>Ends the running transfer (connection lost, helper restarted).</summary>
    public void Fail(string reason)
    {
        var active = _active;
        if (active == null) return;
        active.Accepted.TrySetResult(new FileAccept(active.Id, false, null, reason));
        active.Finished.TrySetResult(reason);
    }

    private async Task<Result> RunExclusiveAsync(Func<Task<Result>> work)
    {
        _pending++;
        try
        {
            await _gate.WaitAsync();
            try
            {
                return await work();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result.Fail(ex.Message);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _pending--;
            _implicitBatch = null;
            if (_pending == 0 && _batch == null) ProgressChanged?.Invoke(null);
        }
    }

    private void StartFile(string name, long size, string implicitTitle)
    {
        if (_batch == null) _implicitBatch = new TransferBatch(implicitTitle, 1, Math.Max(0, size));
        CurrentBatch.StartFile(name, size);
        Publish(force: true);
    }

    private void UpdateFile(long done, long size)
    {
        if (_batch == null && _implicitBatch == null) return;
        CurrentBatch.UpdateFile(done, size);
        Publish(force: false);
    }

    private void FinishFile()
    {
        if (_batch == null && _implicitBatch == null) return;
        CurrentBatch.FinishFile();
        Publish(force: true);
    }

    /// <summary>At most every 100 ms while bytes flow, so many small files don't make the panel flicker.</summary>
    private void Publish(bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastReport < ReportInterval) return;
        _lastReport = now;
        ProgressChanged?.Invoke(_batch ?? _implicitBatch);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}

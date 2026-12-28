using System.IO;
using System.Windows;
using RemoteSwitcher.App.Views;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;
using Clipboard = System.Windows.Clipboard;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// Clipboard of one live tab (UI thread only):
/// text is mirrored both ways; files and images copied on this PC are uploaded and pasted remotely on
/// Ctrl+V; files copied on the remote PC are fetched into a temp folder and put on this PC's clipboard, and
/// images copied there are put on this PC's clipboard as they arrive.
/// Whichever PC copied last wins: after a copy/cut on the remote PC, Ctrl+V is the remote PC's own paste.
/// </summary>
internal sealed class LiveClipboard
{
    /// <summary>Files copied on the remote PC up to this size are fetched without asking.</summary>
    private const long AutoFetchLimit = 200L * 1024 * 1024;

    /// <summary>Wait between placing files on the remote clipboard and pressing Ctrl+V there.</summary>
    internal static readonly TimeSpan ClipboardSettle = TimeSpan.FromMilliseconds(150);

    private readonly Func<AgentClient?> _client;
    private readonly LiveTransfers _transfers;
    private readonly Func<bool> _isActive;
    private readonly Func<CancellationToken> _transferToken;
    private readonly Action<string> _notice;
    private readonly Func<CancellationToken, Task> _sendRemotePaste;
    private readonly Func<Window?> _owner;
    private readonly Dictionary<Guid, TaskCompletionSource<ClipboardUploadDone>> _commits = new();

    private string? _lastTextFromRemote;
    private string? _lastTextSent;
    private string? _pendingRemoteText;
    private ClipboardFileList? _pendingRemoteFiles;
    private CancellationTokenSource? _remoteFetchCts;
    private CancellationTokenSource? _pasteCts;
    private bool _viewOnly;

    private IReadOnlyList<string>? _localFiles;
    private string? _localFilesFromRemoteSignature;
    private string? _lastPastedSignature;
    private Guid _lastPastedBatch;
    private readonly ClipboardRecency _recency = new();

    // Images. Bytes change on the way through the clipboard, so images are told apart by the clipboard
    // sequence number: the one this tab's own write left, and the one of an image copied on this PC
    private readonly ClipboardImageAssembler _incomingImage = new();
    private byte[]? _pendingRemoteImage;
    private uint _imageFromRemoteSequence;
    private uint? _localImageSequence;
    private uint? _lastPastedImageSequence;
    /// <summary>Counts copies arriving from the remote PC: a slower, older one must not overwrite a newer one.</summary>
    private int _remoteCopies;

    /// <summary>The local clipboard's image; replaced by tests, which must never touch the real clipboard.</summary>
    internal Func<(byte[] Data, bool IsPng)?> ReadLocalImage { get; set; } = ReadClipboardImage;

    /// <summary>Puts an image (PNG, DIB) on the local clipboard and returns the sequence number it left.</summary>
    internal Func<byte[], byte[], uint> WriteLocalImage { get; set; } = WriteClipboardImage;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public LiveClipboard(Func<AgentClient?> client, LiveTransfers transfers, Func<bool> isActive, Func<CancellationToken> transferToken,
        Action<string> notice, Func<CancellationToken, Task> sendRemotePaste, Func<Window?> owner)
    {
        _client = client;
        _transfers = transfers;
        _isActive = isActive;
        _transferToken = transferToken;
        _notice = notice;
        _sendRemotePaste = sendRemotePaste;
        _owner = owner;
    }

    public bool IsPasteInProgress { get; private set; }

    /// <summary>
    /// Read mode: this PC's clipboard text and files are not sent (a paste in progress is cancelled before
    /// its Ctrl+V); what the remote PC copies still arrives.
    /// </summary>
    public bool ViewOnly
    {
        get => _viewOnly;
        set
        {
            _viewOnly = value;
            if (value) _pasteCts?.Cancel();
        }
    }

    /// <summary>
    /// Local clipboard changed (or the tab became active): text goes to the remote PC right away; copied
    /// files and images are only remembered and sent on Ctrl+V.
    /// </summary>
    public void SyncLocal()
    {
        var client = _client();
        if (client == null) return;

        uint sequence = GetClipboardSequenceNumber();
        string? text = null;
        try
        {
            _localImageSequence = null;
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                _localFiles = files;
                _recency.LocalObserved(sequence, ownWrite: FileSignature(files) == _localFilesFromRemoteSignature);
                return;
            }
            _localFiles = null;
            if (Clipboard.ContainsText())
            {
                // Also when an image comes with it (cells copied in Excel): text is what gets pasted
                text = Clipboard.GetText();
            }
            else if (Clipboard.ContainsData(ClipboardImages.PngFormat) || Clipboard.ContainsData(ClipboardImages.DibFormat) || Clipboard.ContainsImage())
            {
                bool fromRemote = sequence == _imageFromRemoteSequence;
                if (!fromRemote) _localImageSequence = sequence;
                _recency.LocalObserved(sequence, ownWrite: fromRemote);
                return;
            }
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return; // another app holds the clipboard; the next change will try again
        }
        _recency.LocalObserved(sequence, ownWrite: text != null && text == _lastTextFromRemote);

        if (ViewOnly || string.IsNullOrEmpty(text) || text.Length > ProtocolConstants.MaxClipboardChars) return;
        if (text == _lastTextFromRemote || text == _lastTextSent) return;
        _lastTextSent = text;
        client.Send(new ClipboardText(text));
    }

    /// <summary>Applies what arrived while the tab was in the background.</summary>
    public void ApplyPending()
    {
        if (_pendingRemoteText == null && _pendingRemoteFiles == null && _pendingRemoteImage == null) return;
        if (!_recency.RemoteCopyStillNewest(GetClipboardSequenceNumber()))
        {
            // copied on this PC after that: the newer local copy stays on the clipboard
            _pendingRemoteText = null;
            _pendingRemoteFiles = null;
            _pendingRemoteImage = null;
            return;
        }

        if (_pendingRemoteText != null)
        {
            ApplyRemoteText(_pendingRemoteText);
            _pendingRemoteText = null;
        }
        if (_pendingRemoteImage != null)
        {
            _ = ApplyRemoteImageAsync(_pendingRemoteImage);
            _pendingRemoteImage = null;
        }
        if (_pendingRemoteFiles != null)
        {
            var files = _pendingRemoteFiles;
            _pendingRemoteFiles = null;
            OnRemoteFiles(files);
        }
    }

    /// <summary>Ctrl+C / Ctrl+X was sent to the remote PC.</summary>
    public void OnRemoteCopyKey() => _recency.RemoteCopied(GetClipboardSequenceNumber());

    public void OnRemoteText(string text)
    {
        _incomingImage.Reset(); // text overtakes image pieces on the wire: the older image must not finish and win
        _remoteFetchCts?.Cancel(); // or older files would land over this text when they finish
        _remoteCopies++;
        _recency.RemoteCopied(GetClipboardSequenceNumber());
        if (_isActive())
        {
            ApplyRemoteText(text);
        }
        else
        {
            _pendingRemoteText = text;
            _pendingRemoteImage = null; // the newer copy wins
            _pendingRemoteFiles = null;
        }
    }

    /// <summary>A piece of an image copied on the remote PC; the whole image goes on this PC's clipboard.</summary>
    public void OnRemoteImageChunk(ClipboardImage chunk)
    {
        if (chunk.Offset == 0)
        {
            // copied there now; what is copied here while the rest arrives still wins
            _remoteCopies++;
            _recency.RemoteCopied(GetClipboardSequenceNumber());
            _remoteFetchCts?.Cancel(); // or older files would land before this image is complete, and it would be dropped
            _pendingRemoteText = null; // the newer copy wins, also when the tab is activated while it is still coming
            _pendingRemoteImage = null;
            _pendingRemoteFiles = null;
        }
        if (_incomingImage.Add(chunk) is not { } png) return;

        if (_isActive())
        {
            _ = ApplyRemoteImageAsync(png);
        }
        else
        {
            _pendingRemoteImage = png;
            _pendingRemoteText = null;
            _pendingRemoteFiles = null;
        }
    }

    public void OnCommitDone(ClipboardUploadDone done)
    {
        if (_commits.Remove(done.BatchId, out var commit)) commit.TrySetResult(done);
    }

    /// <summary>
    /// Called on Ctrl+V (inside the keyboard hook: must return at once): starts a paste when files or an
    /// image copied on this PC are the newest copy.
    /// </summary>
    public bool TryStartLocalPaste()
    {
        // Copied or cut on the remote PC after this PC's copy: let the remote PC paste its own
        if (ViewOnly || IsPasteInProgress || _recency.RemoteIsNewer) return false;
        if (_localFiles is { } files)
        {
            if (FileSignature(files) == _localFilesFromRemoteSignature) return false;
            _ = PasteLocalFilesAsync(files);
            return true;
        }
        if (_localImageSequence is { } sequence)
        {
            _ = PasteLocalImageAsync(sequence);
            return true;
        }
        return false;
    }

    /// <summary>A new connection: the remote PC has not seen this PC's clipboard text yet.</summary>
    public void OnConnected() => _lastTextSent = null;

    /// <summary>The agent lost its staging state (connection lost, helper restarted).</summary>
    public void Reset()
    {
        _lastPastedBatch = Guid.Empty;
        _lastPastedSignature = null;
        _lastPastedImageSequence = null;
        _incomingImage.Reset();
        _pendingRemoteFiles = null; // paths on the connection that is gone: after a reconnect they may be another PC's
        _remoteFetchCts?.Cancel();
        foreach (var pending in _commits.Values) pending.TrySetCanceled();
        _commits.Clear();
    }

    /// <summary>Puts an image copied on the remote PC on this PC's clipboard (decoded off the UI thread).</summary>
    private async Task ApplyRemoteImageAsync(byte[] png)
    {
        int copy = _remoteCopies;
        byte[] dib;
        try
        {
            dib = await Task.Run(() => ClipboardImages.PngToDib(png));
        }
        catch (InvalidDataException ex)
        {
            _notice($"원격 PC에서 복사한 이미지를 받지 못했습니다: {ex.Message}");
            return;
        }

        // Something newer was copied meanwhile, there or here: that stays
        if (copy != _remoteCopies || !_recency.RemoteCopyStillNewest(GetClipboardSequenceNumber())) return;
        try
        {
            _imageFromRemoteSequence = WriteLocalImage(png, dib);
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    /// <summary>Uploads the image copied on this PC to the remote clipboard, then presses Ctrl+V there.</summary>
    private async Task PasteLocalImageAsync(uint sequence)
    {
        IsPasteInProgress = true;
        var pasteCts = CancellationTokenSource.CreateLinkedTokenSource(_transferToken());
        _pasteCts = pasteCts;
        var token = pasteCts.Token;
        try
        {
            await Task.Yield(); // out of the keyboard hook before touching the clipboard
            if (sequence == _lastPastedImageSequence)
            {
                await PasteOnRemoteAsync(token); // the same copy is already on the remote clipboard
                return;
            }

            if (ReadLocalImage() is not { } image)
            {
                await _sendRemotePaste(token); // gone meanwhile: an ordinary Ctrl+V
                return;
            }
            byte[] png = await Task.Run(() => ClipboardImages.ToAcceptablePng(image.Data, image.IsPng), token);
            var client = _client();
            if (client == null) return;

            var id = Guid.NewGuid();
            var done = new TaskCompletionSource<ClipboardUploadDone>(TaskCreationOptions.RunContinuationsAsynchronously);
            _commits[id] = done;
            ClipboardUploadDone result;
            try
            {
                if (png.Length >= 1024 * 1024) _notice($"원격 PC로 이미지를 보내는 중입니다 ({LiveTransfers.FormatSize(png.Length)})...");
                foreach (var chunk in ClipboardImages.Split(id, png))
                {
                    await client.WaitForFileCapacityAsync(token);
                    client.Send(chunk);
                }
                result = await done.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }
            catch (TimeoutException)
            {
                _notice("이미지 붙여넣기 실패: 원격 PC가 응답하지 않습니다.");
                return;
            }
            finally
            {
                _commits.Remove(id);
            }

            if (!result.Success)
            {
                _notice($"이미지 붙여넣기 실패: {result.Error}");
                return;
            }
            _lastPastedImageSequence = sequence;
            await PasteOnRemoteAsync(token);
        }
        catch (OperationCanceledException)
        {
            _notice("이미지 붙여넣기를 취소했습니다.");
        }
        catch (InvalidDataException ex)
        {
            _notice($"이미지를 보내지 못했습니다: {ex.Message}");
        }
        finally
        {
            IsPasteInProgress = false;
            if (_pasteCts == pasteCts) _pasteCts = null;
            pasteCts.Dispose();
        }
    }

    private static (byte[] Data, bool IsPng)? ReadClipboardImage()
    {
        try
        {
            return System.Windows.Forms.Clipboard.GetDataObject() is { } data ? ClipboardImages.Read(data.GetData) : null;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private static uint WriteClipboardImage(byte[] png, byte[] dib)
    {
        // As PNG (keeps transparency; Office, browsers and chat apps read it) and as a DIB for everything else
        var data = new System.Windows.Forms.DataObject();
        data.SetData(ClipboardImages.PngFormat, false, new MemoryStream(png));
        data.SetData(ClipboardImages.DibFormat, false, new MemoryStream(dib));
        System.Windows.Forms.Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 50);
        return GetClipboardSequenceNumber();
    }

    private void ApplyRemoteText(string text)
    {
        _lastTextFromRemote = text;
        _lastTextSent = null;
        try
        {
            Clipboard.SetDataObject(text, true);
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    /// <summary>"a/b, c 외 3개" for a notice.</summary>
    internal static string DescribeSkipped(IReadOnlyList<string> skipped)
    {
        const int Shown = 2;
        string names = string.Join(", ", skipped.Take(Shown).Select(p => p.Replace('/', '\\')));
        return skipped.Count > Shown ? $"{names} 외 {skipped.Count - Shown}개" : names;
    }

    private static string FileSignature(IEnumerable<string> paths) =>
        string.Join("|", paths.Select(p => p.TrimEnd('\\').ToUpperInvariant()));

    /// <summary>Paths plus size and last write of every file, so an edited file is uploaded again.</summary>
    private static string ContentSignature(IEnumerable<ClipboardFileEntry> entries)
    {
        var text = new System.Text.StringBuilder();
        foreach (var entry in entries)
        {
            text.Append(entry.FullPath.ToUpperInvariant()).Append('|').Append(entry.Size).Append('|');
            if (!entry.IsDirectory)
            {
                try { text.Append(File.GetLastWriteTimeUtc(entry.FullPath).Ticks); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            text.Append('\n');
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Uploads the copied files into a clipboard batch, puts them on the remote clipboard, then pastes.</summary>
    private async Task PasteLocalFilesAsync(IReadOnlyList<string> files)
    {
        IsPasteInProgress = true;
        var pasteCts = CancellationTokenSource.CreateLinkedTokenSource(_transferToken());
        _pasteCts = pasteCts;
        var token = pasteCts.Token;
        try
        {
            var (entries, truncated, skipped, signature) = await Task.Run(() =>
            {
                var (list, cut, unreadable) = ClipboardFileLister.List(files);
                return (list, cut, unreadable, cut ? "" : ContentSignature(list));
            }, token);
            if (truncated)
            {
                _notice($"파일이 너무 많아 붙여넣을 수 없습니다 ({ClipboardFileLister.MaxEntries:N0}개 초과).");
                return;
            }
            var topLevel = entries.Where(e => !e.RelativePath.Contains('/')).Select(e => e.RelativePath).ToList();
            if (topLevel.Count == 0)
            {
                if (skipped.Count > 0) _notice($"폴더를 읽을 수 없어 붙여넣지 못했습니다: {DescribeSkipped(skipped)}");
                return;
            }

            if (signature == _lastPastedSignature && _lastPastedBatch != Guid.Empty
                && await CommitAsync(_lastPastedBatch, topLevel, token) == null)
            {
                await PasteOnRemoteAsync(token); // unchanged and already on the remote PC: just paste again
                return;
            }

            var batch = Guid.NewGuid();
            var uploads = entries.Where(e => !e.IsDirectory).ToList();
            using (_transfers.BeginBatch("원격 PC에 붙여넣을 파일 보내는 중", uploads.Count, uploads.Sum(e => e.Size)))
            {
                foreach (var entry in entries)
                {
                    LiveTransfers.Result result;
                    if (entry.IsDirectory)
                    {
                        result = await _transfers.CreateRemoteDirectoryAsync(batch, entry.RelativePath, token);
                    }
                    else
                    {
                        var item = entry;
                        result = await _transfers.UploadAsync(item.FullPath,
                            id => new ClipboardUploadEntry(batch, id, item.RelativePath, item.Size, false),
                            item.RelativePath.Replace('/', '\\'), token);
                    }

                    if (!result.Success)
                    {
                        _notice($"붙여넣기 실패 ({Path.GetFileName(entry.FullPath)}): {result.Error}");
                        return;
                    }
                }
            }

            string? error = await CommitAsync(batch, topLevel, token);
            if (error != null)
            {
                _notice($"붙여넣기 실패: {error}");
                return;
            }

            _lastPastedSignature = signature;
            _lastPastedBatch = batch;
            await PasteOnRemoteAsync(token);
            _notice(skipped.Count > 0
                ? $"원격 PC에 붙여넣었습니다 ({topLevel.Count}개). 읽을 수 없는 폴더는 빼고 보냈습니다: {DescribeSkipped(skipped)}"
                : $"원격 PC에 붙여넣었습니다 ({topLevel.Count}개). 붙여넣어지지 않았다면 원격 탐색기에서 마우스 오른쪽 → 붙여넣기를 해 보세요.");
        }
        catch (OperationCanceledException)
        {
            _notice("파일 붙여넣기를 취소했습니다.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice($"붙여넣기 실패: {ex.Message}");
        }
        finally
        {
            IsPasteInProgress = false;
            if (_pasteCts == pasteCts) _pasteCts = null;
            pasteCts.Dispose();
        }
    }

    /// <summary>Gives the remote PC a moment to take in the new clipboard, then presses Ctrl+V there.</summary>
    private async Task PasteOnRemoteAsync(CancellationToken token)
    {
        await Task.Delay(ClipboardSettle, token);
        await _sendRemotePaste(token); // read mode turned on meanwhile: no Ctrl+V (or no V, if Ctrl is already down)
        token.ThrowIfCancellationRequested();
    }

    /// <returns>null when the batch is now on the remote clipboard, else the reason.</returns>
    private async Task<string?> CommitAsync(Guid batch, IReadOnlyList<string> topLevel, CancellationToken token)
    {
        var client = _client();
        if (client == null) return "원격 도구에 연결되어 있지 않습니다.";

        var tcs = new TaskCompletionSource<ClipboardUploadDone>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commits[batch] = tcs;
        try
        {
            client.Send(new ClipboardUploadCommit(batch, topLevel));
            var done = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            return done.Success ? null : done.Error ?? "원격 PC의 클립보드에 넣지 못했습니다.";
        }
        catch (TimeoutException)
        {
            return "원격 PC가 응답하지 않습니다.";
        }
        finally
        {
            _commits.Remove(batch);
        }
    }

    /// <summary>Files were copied on the remote PC: fetch them into a local temp folder and put them on this PC's clipboard.</summary>
    public async void OnRemoteFiles(ClipboardFileList list)
    {
        // The older copy being fetched is stale, whatever becomes of this one (background tab, too many, declined)
        _remoteFetchCts?.Cancel();
        _incomingImage.Reset(); // likewise an older image still coming in
        int copy = ++_remoteCopies;
        var client = _client();
        _recency.RemoteCopied(GetClipboardSequenceNumber());
        if (!_isActive())
        {
            _pendingRemoteFiles = list; // fetched when the tab becomes active
            _pendingRemoteText = null; // the newer copy wins
            _pendingRemoteImage = null;
            return;
        }

        if (list.Truncated)
        {
            _notice($"원격 PC에서 복사한 파일이 너무 많아 이 PC로 가져오지 않았습니다 ({ClipboardFileLister.MaxEntries:N0}개 초과). 압축 파일로 묶어서 복사해 보세요.");
            return;
        }
        if (list.Entries.Count == 0)
        {
            if (list.Skipped.Count > 0) _notice($"원격 PC에서 복사한 폴더를 읽을 수 없어 가져오지 못했습니다: {DescribeSkipped(list.Skipped)}");
            return;
        }

        long total = list.TotalSize;
        if (total > AutoFetchLimit)
        {
            var answer = CustomMessageBox.Show(_owner(),
                $"원격 PC에서 복사한 파일이 {LiveTransfers.FormatSize(total)}입니다.\n이 PC에서 붙여넣을 수 있도록 지금 받을까요?",
                "원격 파일 복사", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            // Messages keep coming in while the box is open: the answer is about this copy on this connection only
            if (copy != _remoteCopies || client != _client())
            {
                _notice("그 사이 원격 PC에서 새로 복사했거나 연결이 바뀌어 이 파일은 받지 않았습니다.");
                return;
            }
        }

        var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(_transferToken());
        _remoteFetchCts = fetchCts;
        var token = fetchCts.Token;

        string root = Path.Combine(Path.GetTempPath(), "RemoteSwitcher", "Clipboard");
        string batchFolder = Path.Combine(root, list.BatchId.ToString("N"));
        CleanOldFolders(root);

        try
        {
            using var progress = _transfers.BeginBatch("원격 PC에서 복사한 파일 받는 중",
                list.Entries.Count(e => !e.IsDirectory), list.TotalSize);
            var topLevel = new List<string>();
            foreach (var entry in list.Entries)
            {
                if (!FileNameRules.IsSafeRelativePath(entry.RelativePath)) continue; // never write outside the batch folder
                string local = Path.Combine(new[] { batchFolder }.Concat(FileNameRules.SplitRelativePath(entry.RelativePath)).ToArray());
                if (!entry.RelativePath.Contains('/')) topLevel.Add(local);

                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(local);
                    continue;
                }

                var result = await _transfers.DownloadAsync(entry.FullPath, local,
                    entry.RelativePath.Replace('/', '\\'), entry.Size, token);
                if (!result.Success)
                {
                    _notice($"원격 파일 복사 실패 ({Path.GetFileName(local)}): {result.Error}");
                    return;
                }
            }

            if (topLevel.Count == 0 || token.IsCancellationRequested) return;
            if (copy != _remoteCopies) return; // a newer remote copy took over: the notice below is only for this PC's own
            if (!_recency.RemoteCopyStillNewest(GetClipboardSequenceNumber()))
            {
                // copied on this PC while the files were coming: the newer local copy stays
                _notice("원격 PC에서 복사한 파일을 받았지만, 그 사이 이 PC에서 새로 복사한 내용이 있어 클립보드는 바꾸지 않았습니다.");
                return;
            }

            var dropList = new System.Collections.Specialized.StringCollection();
            dropList.AddRange(topLevel.ToArray());
            var data = new System.Windows.DataObject();
            data.SetFileDropList(dropList);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes((int)System.Windows.DragDropEffects.Copy)));
            _localFilesFromRemoteSignature = FileSignature(topLevel);
            Clipboard.SetDataObject(data, true);
            _notice(list.Skipped.Count > 0
                ? $"원격 PC에서 복사한 항목 {topLevel.Count}개를 받았습니다. 읽을 수 없는 폴더는 빠졌습니다: {DescribeSkipped(list.Skipped)}"
                : $"원격 PC에서 복사한 항목 {topLevel.Count}개를 받았습니다. 이 PC에서 Ctrl+V로 붙여넣을 수 있습니다.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            _notice($"원격 파일 복사 실패: {ex.Message}");
        }
        finally
        {
            if (_remoteFetchCts == fetchCts) _remoteFetchCts = null;
            fetchCts.Dispose();
        }
    }

    private static void CleanOldFolders(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (DateTime.UtcNow - dir.CreationTimeUtc < TimeSpan.FromDays(1)) continue;
                try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

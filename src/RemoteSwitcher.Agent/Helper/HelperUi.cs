using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Files;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// The helper's only UI thread: the "remote control in progress" banner on the remote screen, and the
/// clipboard (text and copied files), which needs a window.
/// </summary>
public sealed class HelperUi : IDisposable
{
    private readonly IMessageSink _sink;
    private readonly AgentLog _log;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private UiWindow? _window;

    public HelperUi(IMessageSink sink, AgentLog log)
    {
        _sink = sink;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "HelperUi" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start()
    {
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void ShowBanner(string clientName) => Post(window => window.Banner.Show(clientName));

    public void SetClipboardText(string text) => Post(window => window.ApplyRemoteText(text));

    private readonly ClipboardImageAssembler _incomingImage = new();

    /// <summary>
    /// A piece of an image copied on the viewer's PC (called on the pipe reader thread only). The whole image
    /// goes on the clipboard, then the viewer is told so it can press Ctrl+V.
    /// </summary>
    public void ReceiveImageChunk(ClipboardImage chunk)
    {
        if (_incomingImage.Add(chunk) is not { } png) return;
        Guid id = chunk.Id;
        _ = Task.Run(() =>
        {
            string? error = null;
            try
            {
                byte[] dib = ClipboardImages.PngToDib(png); // decoded off the UI thread
                var window = _window;
                bool applied = window != null && !window.IsDisposed && (bool)window.Invoke(() => window.ApplyRemoteImage(png, dib));
                if (!applied) error = "원격 PC의 클립보드에 이미지를 넣지 못했습니다.";
            }
            catch (InvalidDataException ex)
            {
                error = ex.Message;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                error = "원격 PC의 클립보드에 이미지를 넣지 못했습니다.";
            }
            if (error != null) _log.Warn($"Image from the viewer not put on the clipboard: {error}");
            _sink.Send(new ClipboardUploadDone(id, error == null, error));
        });
    }

    /// <summary>Puts files on the clipboard as if copied in Explorer (blocks until done; called off the UI thread).</summary>
    public bool SetClipboardFiles(IReadOnlyList<string> paths)
    {
        var window = _window;
        if (window == null || window.IsDisposed) return false;
        try
        {
            return (bool)window.Invoke(() => window.ApplyRemoteFiles(paths));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        Post(_ => Application.ExitThread());
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Post(Action<UiWindow> action)
    {
        var window = _window;
        if (window == null || window.IsDisposed) return;
        try { window.BeginInvoke(() => action(window)); }
        catch (InvalidOperationException) { } // handle gone during shutdown
    }

    private void Run()
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            _window = new UiWindow(_sink, _log);
            _ = _window.Handle; // create the hidden window so it listens to the clipboard right away
            _ready.Set();
            Application.Run();
        }
        catch (Exception ex)
        {
            _log.Error("Helper UI thread failed", ex);
            _ready.Set();
        }
        finally
        {
            _window?.Banner.Dispose();
            _window?.Dispose();
        }
    }

    /// <summary>Hidden window: invoke target for the UI thread and clipboard listener.</summary>
    private sealed class UiWindow : Form
    {
        private const int WM_CLIPBOARDUPDATE = 0x031D;

        private readonly IMessageSink _sink;
        private readonly AgentLog _log;
        // Only short-lived de-duplication: our own clipboard writes echo back once, and Windows may report one
        // copy several times. Copying the same thing again later must still be sent.
        private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(1);
        private readonly RecentValue _textFromRemote = new();
        private readonly RecentValue _textSent = new();
        private readonly RecentValue _filesFromRemote = new();
        private readonly RecentValue _filesSent = new();
        private readonly RecentValue _imageSent = new();
        private readonly RecentValue _imageRefused = new();
        // Image bytes change on the way through the clipboard (format conversions), so our own image write is
        // recognized by the clipboard sequence number it left behind instead of by its content
        private uint _ownImageSequence;
        private static readonly uint PngClipboardFormat = AgentNative.RegisterClipboardFormat(ClipboardImages.PngFormat);
        /// <summary>Raw clipboard data larger than this is not read (a 40-megapixel 32-bit DIB is 160 MB).</summary>
        private const long MaxRawImageBytes = 200L * 1024 * 1024;
        private readonly bool _runsAsSystem = System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem;
        private bool _userReadRunning;
        private bool _userReadAgain;
        private bool _userReadAgainImageVisible;

        public UiWindow(IMessageSink sink, AgentLog log)
        {
            _sink = sink;
            _log = log;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Banner = new BannerWindow();
        }

        public BannerWindow Banner { get; }

        protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!AgentNative.AddClipboardFormatListener(Handle))
            {
                _log.Warn($"AddClipboardFormatListener failed ({Marshal.GetLastWin32Error()})");
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            AgentNative.RemoveClipboardFormatListener(Handle);
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE) OnClipboardChanged();
            base.WndProc(ref m);
        }

        public void ApplyRemoteText(string text)
        {
            try
            {
                _textFromRemote.Set(text, EchoWindow);
                if (text.Length == 0) Clipboard.Clear();
                else Clipboard.SetDataObject(text, copy: true, retryTimes: 5, retryDelay: 50);
            }
            catch (ExternalException ex)
            {
                _log.Warn($"Could not set the clipboard: {ex.Message}");
            }
        }

        public bool ApplyRemoteFiles(IReadOnlyList<string> paths)
        {
            try
            {
                var list = new StringCollection();
                list.AddRange(paths.ToArray());
                _filesFromRemote.Set(Signature(paths), EchoWindow);
                var data = new DataObject();
                data.SetFileDropList(list);
                // "Copy", so pasting into Explorer copies rather than moves out of the staging folder
                data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy)));
                Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 50);

                // Read it back: what Explorer will see on Ctrl+V
                int found = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Count : -1;
                _log.Info($"Clipboard now holds {found} file(s) (expected {paths.Count})");
                return found == paths.Count;
            }
            catch (ExternalException ex)
            {
                _log.Warn($"Could not put files on the clipboard: {ex.Message}");
                return false;
            }
        }

        /// <summary>Puts an image from the viewer on the clipboard as PNG and as a DIB.</summary>
        public bool ApplyRemoteImage(byte[] png, byte[] dib)
        {
            try
            {
                var data = new DataObject();
                data.SetData(ClipboardImages.PngFormat, false, new MemoryStream(png));
                data.SetData(DataFormats.Dib, false, new MemoryStream(dib));
                Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 50);
                _ownImageSequence = AgentNative.GetClipboardSequenceNumber();

                bool present = AgentNative.IsClipboardFormatAvailable(AgentNative.CF_DIB);
                _log.Info($"Clipboard now holds an image ({png.Length} bytes as PNG): {present}");
                return present;
            }
            catch (ExternalException ex)
            {
                _log.Warn($"Could not put the image on the clipboard: {ex.Message}");
                return false;
            }
        }

        private void OnClipboardChanged()
        {
            // Our own image write echoing back (each write can notify more than once)
            if (IsOwnImageWrite()) return;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (ReadCopiedFiles() is { } paths)
                    {
                        OnFilesCopied(paths);
                    }
                    else if (Clipboard.ContainsFileDropList()) // OLE clipboard of the same user (console mode)
                    {
                        OnFilesCopied(Clipboard.GetFileDropList().Cast<string>().ToList());
                    }
                    else if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    {
                        // Also when an image comes with it (cells copied in Excel): text is what gets pasted
                        OnTextCopied(Clipboard.GetText(TextDataFormat.UnicodeText));
                    }
                    else if (_runsAsSystem)
                    {
                        // SYSTEM sees only standard formats: not an app's own "PNG" (which keeps transparency), and
                        // nothing of Explorer's OLE data. The signed-in user reads it; a bitmap SYSTEM can see is the
                        // fallback when they find no PNG.
                        ReadAsUser(imageVisible: AgentNative.IsClipboardFormatAvailable(AgentNative.CF_DIB));
                    }
                    else if (ReadCopiedImage() is { } image)
                    {
                        OnImageCopied(image.Data, image.IsPng);
                    }
                    return;
                }
                catch (ExternalException)
                {
                    Thread.Sleep(30); // another app holds the clipboard open
                }
            }
        }

        private bool IsOwnImageWrite() => _ownImageSequence != 0 && AgentNative.GetClipboardSequenceNumber() == _ownImageSequence;

        /// <summary>Runs <see cref="UserClipboardReader"/> off the UI thread; one at a time, the latest change wins.</summary>
        /// <param name="imageVisible">This process can read the copied image as a bitmap: the user only looks for the app's own PNG.</param>
        private void ReadAsUser(bool imageVisible)
        {
            if (_userReadRunning)
            {
                _userReadAgain = true;
                _userReadAgainImageVisible = imageVisible;
                return;
            }
            _userReadRunning = true;
            _log.Info(imageVisible ? "Reading the clipboard as the signed-in user (the app's own PNG)" : "Reading the clipboard as the signed-in user");
            _ = Task.Run(() =>
            {
                UserClipboardReader.Content? content = null;
                try
                {
                    content = UserClipboardReader.Read(_log, pngOnly: imageVisible);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Reading the clipboard as the user failed: {ex.Message}");
                }

                try
                {
                    BeginInvoke(() =>
                    {
                        _userReadRunning = false;
                        if (_userReadAgain)
                        {
                            _userReadAgain = false;
                            ReadAsUser(_userReadAgainImageVisible);
                            return;
                        }
                        if (IsOwnImageWrite()) return; // an image from the viewer was put on the clipboard meanwhile
                        UserClipboardReader.Deliver(content, imageVisible ? ReadCopiedImageRetrying : null,
                            new UserClipboardReader.Handlers(OnFilesCopied, OnTextCopied, OnImageCopied, OnImageRefused));
                    });
                }
                catch (InvalidOperationException)
                {
                    // the window is gone (helper exiting)
                }
            });
        }

        /// <summary>
        /// Files copied in Explorer, read as plain CF_HDROP. Not through the OLE clipboard: the helper runs as
        /// SYSTEM, and OLE cannot reach the signed-in user's Explorer data object, so files copied there
        /// were never seen (text worked because it is a plain clipboard format).
        /// </summary>
        /// <returns>null when no files are on the clipboard.</returns>
        /// <exception cref="ExternalException">Another app holds the clipboard open.</exception>
        private List<string>? ReadCopiedFiles()
        {
            if (!AgentNative.IsClipboardFormatAvailable(AgentNative.CF_HDROP)) return null;
            if (!AgentNative.OpenClipboard(Handle)) throw new ExternalException("The clipboard is in use.", Marshal.GetLastWin32Error());
            try
            {
                IntPtr drop = AgentNative.GetClipboardData(AgentNative.CF_HDROP);
                if (drop == IntPtr.Zero)
                {
                    _log.Warn($"Copied files could not be read from the clipboard ({Marshal.GetLastWin32Error()})");
                    return null;
                }

                uint count = AgentNative.DragQueryFile(drop, uint.MaxValue, null, 0);
                var paths = new List<string>((int)Math.Min(count, 1000));
                for (uint i = 0; i < count; i++)
                {
                    uint length = AgentNative.DragQueryFile(drop, i, null, 0);
                    var buffer = new char[length + 1];
                    if (AgentNative.DragQueryFile(drop, i, buffer, length + 1) > 0) paths.Add(new string(buffer, 0, (int)length));
                }
                return paths;
            }
            finally
            {
                AgentNative.CloseClipboard();
            }
        }

        /// <summary><see cref="ReadCopiedImage"/>, tried again while another app holds the clipboard open.</summary>
        private (byte[] Data, bool IsPng)? ReadCopiedImageRetrying()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    return ReadCopiedImage();
                }
                catch (ExternalException)
                {
                    Thread.Sleep(30);
                }
            }
            return null;
        }

        /// <summary>
        /// A copied image as plain clipboard data: the app's own "PNG" if offered, else CF_DIB (Windows makes it
        /// from CF_BITMAP / CF_DIBV5). Not through OLE, which SYSTEM cannot reach for the user's apps. As SYSTEM
        /// only CF_DIB is visible: registered formats such as "PNG" are not (GetClipboardData: ERROR_NOT_FOUND).
        /// </summary>
        /// <returns>null when there is no image, or it can only be read as the signed-in user.</returns>
        /// <exception cref="ExternalException">Another app holds the clipboard open.</exception>
        private (byte[] Data, bool IsPng)? ReadCopiedImage()
        {
            uint format = AgentNative.IsClipboardFormatAvailable(PngClipboardFormat) ? PngClipboardFormat
                : AgentNative.IsClipboardFormatAvailable(AgentNative.CF_DIB) ? AgentNative.CF_DIB : 0;
            if (format == 0) return null;
            if (!AgentNative.OpenClipboard(Handle)) throw new ExternalException("The clipboard is in use.", Marshal.GetLastWin32Error());
            try
            {
                IntPtr handle = AgentNative.GetClipboardData(format);
                if (handle == IntPtr.Zero) return null;
                ulong size = AgentNative.GlobalSize(handle).ToUInt64();
                if (size == 0 || size > MaxRawImageBytes) return null;
                IntPtr pointer = AgentNative.GlobalLock(handle);
                if (pointer == IntPtr.Zero) return null;
                try
                {
                    var bytes = new byte[size];
                    Marshal.Copy(pointer, bytes, 0, bytes.Length);
                    return (bytes, format == PngClipboardFormat);
                }
                finally
                {
                    AgentNative.GlobalUnlock(handle);
                }
            }
            finally
            {
                AgentNative.CloseClipboard();
            }
        }

        /// <summary>An image copied on this PC goes to the viewer as PNG, in pieces (converted off the UI thread).</summary>
        private void OnImageCopied(byte[] data, bool isPng)
        {
            string signature = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            if (_imageSent.Matches(signature)) return; // Windows reported the same copy again
            _imageSent.Set(signature, RepeatWindow);

            _ = Task.Run(() =>
            {
                try
                {
                    byte[] png = ClipboardImages.ToAcceptablePng(data, isPng);
                    foreach (var chunk in ClipboardImages.Split(Guid.NewGuid(), png)) _sink.Send(chunk);
                }
                catch (InvalidDataException ex)
                {
                    OnImageRefused(ex.Message);
                }
            });
        }

        /// <summary>A copied image that may not be sent (too large): the user is told why, once per copy.</summary>
        private void OnImageRefused(string reason)
        {
            if (_imageRefused.Matches(reason)) return; // Windows reported the same copy again
            _imageRefused.Set(reason, RepeatWindow);
            _log.Warn($"Copied image not sent: {reason}");
            _sink.Send(new Status(AgentStatus.Notice, $"원격 PC에서 복사한 이미지를 보내지 않았습니다. {reason}"));
        }

        private void OnTextCopied(string text)
        {
            if (text.Length > ProtocolConstants.MaxClipboardChars) return;
            if (_textFromRemote.Matches(text) || _textSent.Matches(text)) return; // our own write echoing back
            _textSent.Set(text, RepeatWindow);
            _sink.Send(new ClipboardText(text));
        }

        private void OnFilesCopied(IReadOnlyList<string> paths)
        {
            string signature = Signature(paths);
            if (paths.Count == 0 || _filesFromRemote.Matches(signature) || _filesSent.Matches(signature)) return;
            _filesSent.Set(signature, RepeatWindow);

            // Walking big folders can take a while: keep the UI thread free
            _ = Task.Run(() =>
            {
                try
                {
                    var (entries, truncated, skipped) = ClipboardFileLister.List(paths);
                    if (skipped.Count > 0) _log.Warn($"Copied files: {skipped.Count} unreadable folder(s) left out");
                    // also when nothing at all was readable: the viewer says why the copy did not arrive
                    if (entries.Count > 0 || skipped.Count > 0) _sink.Send(new ClipboardFileList(Guid.NewGuid(), entries, truncated, skipped));
                }
                catch (Exception ex)
                {
                    _log.Warn($"Could not list copied files: {ex.Message}");
                }
            });
        }

        private static string Signature(IEnumerable<string> paths) =>
            string.Join("|", paths.Select(p => p.TrimEnd('\\').ToUpperInvariant()));

        /// <summary>A value remembered for a short time only.</summary>
        private sealed class RecentValue
        {
            private string? _value;
            private long _expiresAt;

            public void Set(string value, TimeSpan lifetime)
            {
                _value = value;
                _expiresAt = Environment.TickCount64 + (long)lifetime.TotalMilliseconds;
            }

            public bool Matches(string value) => _value == value && Environment.TickCount64 < _expiresAt;
        }
    }
}

/// <summary>
/// "원격 제어 중 · HOME" pill at the top of the remote screen: per-pixel alpha (smooth rounded edges),
/// click-through, never activated, and kept out of screen capture so the viewer does not see it.
/// </summary>
public sealed class BannerWindow : NativeWindow, IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int ULW_ALPHA = 2;

    private static readonly Color Background = Color.FromArgb(235, 28, 28, 32);
    private static readonly Color Outline = Color.FromArgb(255, 64, 64, 72);
    private static readonly Color Accent = Color.FromArgb(255, 239, 68, 68);
    private static readonly Color TitleColor = Color.FromArgb(255, 245, 245, 247);
    private static readonly Color DetailColor = Color.FromArgb(255, 160, 160, 170);

    public void Show(string clientName)
    {
        if (Handle == IntPtr.Zero)
        {
            CreateHandle(new CreateParams
            {
                Caption = "RemoteSwitcher",
                Style = WS_POPUP,
                ExStyle = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE,
            });
            AgentNative.SetWindowDisplayAffinity(Handle, AgentNative.WDA_EXCLUDEFROMCAPTURE);
        }

        Render(clientName);
        ShowWindow(Handle, SW_SHOWNOACTIVATE);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
    }

    private void Render(string clientName)
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        float scale = GetDpiForWindow(Handle) / 96f;
        if (scale <= 0) scale = 1;

        using var bitmap = Draw(clientName, scale);
        var area = screen.WorkingArea;
        var position = new POINT { X = area.Left + (area.Width - bitmap.Width) / 2, Y = area.Top + (int)Math.Round(6 * scale) };
        UpdateLayered(bitmap, position);
    }

    /// <summary>Draws the pill (premultiplied ARGB) at the given DPI scale.</summary>
    public static Bitmap Draw(string clientName, float scale)
    {

        // Malgun Gothic for both runs: Korean and Latin glyphs then share one baseline
        using var title = new Font("Malgun Gothic", 13f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var detail = new Font("Malgun Gothic", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        string titleText = "원격 제어 중";
        string detailText = string.IsNullOrWhiteSpace(clientName) ? "" : clientName;

        int height = (int)Math.Round(30 * scale);
        int padX = (int)Math.Round(14 * scale);
        int dot = (int)Math.Round(8 * scale);
        int gap = (int)Math.Round(8 * scale);
        int dividerGap = (int)Math.Round(10 * scale);

        using var format = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
        float titleWidth, detailWidth;
        using (var measure = Graphics.FromHwnd(IntPtr.Zero))
        {
            measure.TextRenderingHint = TextRenderingHint.AntiAlias;
            titleWidth = measure.MeasureString(titleText, title, PointF.Empty, format).Width;
            detailWidth = detailText.Length == 0 ? 0 : measure.MeasureString(detailText, detail, PointF.Empty, format).Width;
        }
        int width = (int)Math.Ceiling(padX + dot + gap + titleWidth + (detailText.Length == 0 ? 0 : dividerGap * 2 + detailWidth) + padX);

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Plain antialiasing: grid fitting spreads Hangul syllables apart at small sizes
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.Clear(Color.Transparent);

            using (var path = RoundedRect(new RectangleF(0.5f, 0.5f, width - 1, height - 1), (height - 1) / 2f))
            using (var fill = new SolidBrush(Background))
            using (var pen = new Pen(Outline, Math.Max(1, scale)))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            float centerY = height / 2f;
            using (var dotBrush = new SolidBrush(Accent))
            using (var halo = new SolidBrush(Color.FromArgb(70, Accent)))
            {
                float x = padX;
                g.FillEllipse(halo, x - dot * 0.35f, centerY - dot * 0.85f, dot * 1.7f, dot * 1.7f);
                g.FillEllipse(dotBrush, x, centerY - dot / 2f, dot, dot);
            }

            // GDI+ text (TextRenderer cannot draw alpha onto a transparent bitmap); both runs centred on one line
            float textX = padX + dot + gap;
            using (var brush = new SolidBrush(TitleColor)) g.DrawString(titleText, title, brush, new RectangleF(textX, 0, width, height), format);
            if (detailText.Length > 0)
            {
                float dividerX = textX + titleWidth + dividerGap;
                using (var divider = new Pen(Outline, Math.Max(1, scale)))
                {
                    g.DrawLine(divider, dividerX, height * 0.3f, dividerX, height * 0.7f);
                }
                using var brush = new SolidBrush(DetailColor);
                g.DrawString(detailText, detail, brush, new RectangleF(dividerX + dividerGap, 0, width, height), format);
            }
        }

        return bitmap;
    }

    private void UpdateLayered(Bitmap bitmap, POINT position)
    {
        IntPtr screenDc = AgentNative.GetDC(IntPtr.Zero);
        IntPtr memoryDc = AgentNative.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
        IntPtr old = AgentNative.SelectObject(memoryDc, hBitmap);
        try
        {
            var size = new SIZE { cx = bitmap.Width, cy = bitmap.Height };
            var source = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref position, ref size, memoryDc, ref source, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            AgentNative.SelectObject(memoryDc, old);
            AgentNative.DeleteObject(hBitmap);
            AgentNative.DeleteDC(memoryDc);
            AgentNative.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 90, 180);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 180);
        path.CloseFigure();
        return path;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol.Files;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// Reads the clipboard as the signed-in user. Explorer (and other OLE apps) offer copied files only through
/// an OLE data object that a SYSTEM process cannot reach: to the helper the clipboard looks empty. The helper
/// therefore starts "RemoteSwitcher.Agent.exe clipboard-read" with the user's token and reads its output.
/// </summary>
public static class UserClipboardReader
{
    public const string Mode = "clipboard-read";
    /// <summary>Second argument: only an app's own PNG counts as an image (the helper reads a bitmap itself).</summary>
    public const string PngOnlyArgument = "png";
    // Long enough for the reader to turn a large copied bitmap into PNG
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <param name="Refused">An image was copied but may not be sent; the reason, for the user.</param>
    public sealed record Content(IReadOnlyList<string>? Files, string? Text, byte[]? Image = null, string? Refused = null);

    public sealed record Handlers(Action<IReadOnlyList<string>> Files, Action<string> Text, Action<byte[], bool> Image, Action<string> Refused);

    /// <summary>
    /// Sends what the reader found. When it found nothing (or could not run), the image the helper can read
    /// itself is sent instead: a SYSTEM process sees only standard formats, so it gets the bitmap where the
    /// signed-in user gets the app's own PNG (which keeps transparency).
    /// </summary>
    /// <param name="readRawImage">The helper's own read, or null when it saw no image.</param>
    public static void Deliver(Content? read, Func<(byte[] Data, bool IsPng)?>? readRawImage, Handlers send)
    {
        if (read?.Files is { } files) send.Files(files);
        else if (read?.Text is { } text) send.Text(text);
        else if (read?.Image is { } png) send.Image(png, true);
        else if (read?.Refused is { } reason) send.Refused(reason); // the same picture another way would be refused too
        else if (readRawImage?.Invoke() is { } raw) send.Image(raw.Data, raw.IsPng);
    }

    /// <summary>Helper side (SYSTEM): runs the reader in the user's session.</summary>
    /// <param name="pngOnly">The helper can read a bitmap itself: only look for the app's own PNG.</param>
    /// <returns>null when nothing readable was found or the reader could not run.</returns>
    public static Content? Read(AgentLog log, bool pngOnly = false)
    {
        uint session = (uint)Process.GetCurrentProcess().SessionId;
        if (!AgentNative.WTSQueryUserToken(session, out SafeAccessTokenHandle token))
        {
            log.Warn($"Copied files: no signed-in user to read the clipboard as ({Marshal.GetLastWin32Error()})");
            return null;
        }

        using (token)
        using (var pipe = new AnonymousPipeServerStream(PipeDirection.In, System.IO.HandleInheritability.Inheritable))
        {
            AgentNative.CreateEnvironmentBlock(out IntPtr environment, token, false);
            AgentNative.PROCESS_INFORMATION info;
            try
            {
                IntPtr output = pipe.ClientSafePipeHandle.DangerousGetHandle();
                var startup = new AgentNative.STARTUPINFO
                {
                    cb = Marshal.SizeOf<AgentNative.STARTUPINFO>(),
                    lpDesktop = @"winsta0\default",
                    dwFlags = AgentNative.STARTF_USESTDHANDLES,
                    hStdOutput = output,
                    hStdError = output,
                };
                uint flags = AgentNative.CREATE_NO_WINDOW | (environment != IntPtr.Zero ? AgentNative.CREATE_UNICODE_ENVIRONMENT : 0);
                string commandLine = $"\"{Environment.ProcessPath}\" {Mode}{(pngOnly ? " " + PngOnlyArgument : "")}";
                if (!AgentNative.CreateProcessAsUser(token, null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment,
                        Path.GetDirectoryName(Environment.ProcessPath), ref startup, out info))
                {
                    log.Warn($"Copied files: could not start the clipboard reader ({new Win32Exception(Marshal.GetLastWin32Error()).Message})");
                    return null;
                }
            }
            finally
            {
                if (environment != IntPtr.Zero) AgentNative.DestroyEnvironmentBlock(environment);
                pipe.DisposeLocalCopyOfClientHandle();
            }

            try
            {
                var reading = new StreamReader(pipe, Encoding.UTF8).ReadToEndAsync();
                if (!reading.Wait(Timeout))
                {
                    AgentNative.TerminateProcess(info.hProcess, 1);
                    log.Warn("Copied files: the clipboard reader did not answer");
                    return null;
                }
                return Parse(reading.Result);
            }
            finally
            {
                AgentNative.CloseHandle(info.hThread);
                AgentNative.CloseHandle(info.hProcess);
            }
        }
    }

    /// <summary>
    /// Reader side (the user): writes "F" + one path per line, "T" + Base64 text, "I" + Base64 PNG, or
    /// "R" + Base64 reason (an image that may not be sent), to stdout.
    /// </summary>
    public static int RunReader(bool pngOnly)
    {
        string? output = null;
        var thread = new Thread(() =>
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
                {
                    output = "F\n" + string.Join("\n", files);
                }
                else if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                {
                    output = "T\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Clipboard.GetText(TextDataFormat.UnicodeText)));
                }
                else if (data != null)
                {
                    var (png, refused) = ReadImage(data.GetData, pngOnly);
                    if (png != null) output = "I\n" + Convert.ToBase64String(png);
                    else if (refused != null) output = "R\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(refused));
                }
            }
            catch (ExternalException)
            {
                // held open by another app: the next clipboard change tries again
            }
        });
        thread.SetApartmentState(ApartmentState.STA); // the OLE clipboard needs an STA
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(8)) || output == null) return 2;

        using var stdout = Console.OpenStandardOutput();
        stdout.Write(Encoding.UTF8.GetBytes(output));
        return 0;
    }

    /// <summary>
    /// The copied image as a PNG that may be sent (converted here, as the user, from a bitmap if needed), or why
    /// it may not be sent. With <paramref name="pngOnly"/>, only the app's own PNG counts.
    /// </summary>
    public static (byte[]? Png, string? Refused) ReadImage(Func<string, object?> getData, bool pngOnly)
    {
        var image = pngOnly
            ? getData(ClipboardImages.PngFormat) is MemoryStream own ? (own.ToArray(), true) : ((byte[], bool)?)null
            : ClipboardImages.Read(getData);
        if (image is not { } found) return (null, null);
        try
        {
            return (ClipboardImages.ToAcceptablePng(found.Item1, found.Item2), null);
        }
        catch (InvalidDataException ex)
        {
            return (null, ex.Message); // too large or unreadable
        }
    }

    public static Content? Parse(string output)
    {
        if (output.StartsWith("F\n", StringComparison.Ordinal))
        {
            var files = output[2..].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return files.Length > 0 ? new Content(files, null) : null;
        }
        if (output.StartsWith("I\n", StringComparison.Ordinal))
        {
            try
            {
                byte[] png = Convert.FromBase64String(output[2..].Trim());
                return png.Length > 0 ? new Content(null, null, png) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
        if (output.StartsWith("R\n", StringComparison.Ordinal))
        {
            try
            {
                string reason = Encoding.UTF8.GetString(Convert.FromBase64String(output[2..].Trim()));
                return reason.Length > 0 ? new Content(null, null, Refused: reason) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
        if (output.StartsWith("T\n", StringComparison.Ordinal))
        {
            try
            {
                return new Content(null, Encoding.UTF8.GetString(Convert.FromBase64String(output[2..].Trim())));
            }
            catch (FormatException)
            {
                return null;
            }
        }
        return null;
    }
}

using System.Diagnostics;
using System.IO.Pipes;
using RemoteSwitcher.Agent.Native;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Agent.Helper;

/// <summary>
/// The helper process: connects back to the service's pipe and serves one viewer until the pipe closes
/// or the parent process exits.
/// </summary>
public static class HelperHost
{
    public static async Task<int> RunAsync(string pipeName, int parentProcessId, AgentLog log)
    {
        using var cts = new CancellationTokenSource();
        WatchParent(parentProcessId, cts, log);

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(10_000, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Error("Could not connect to the agent service", ex);
            return 2;
        }

        await using var connection = new FramedConnection(pipe);
        connection.Start();

        AgentNative.ProcessIdToSessionId((uint)Environment.ProcessId, out uint sessionId);
        log.Info($"Helper connected (session {sessionId})");

        using var streamer = new ScreenStreamer(connection, log);
        using var input = new InputInjector(() => streamer.CurrentMonitor, log);
        using var ui = new HelperUi(connection, log);
        using var audio = new AudioStreamer(connection, log);
        using var files = new FileService(connection, new SessionUserContext(sessionId), log, ui.SetClipboardFiles);

        ui.Start();
        input.Start();
        streamer.Start();

        await ServeAsync(connection, message =>
        {
            switch (message)
            {
                case MouseInput or KeyInput:
                    input.Enqueue(message);
                    streamer.OnInput();
                    break;
                case FrameAck ack: streamer.OnAck(ack.FrameId); break;
                case SelectMonitor select: streamer.SelectMonitor(select.Index); break;
                case SetQuality quality: streamer.SetQuality(quality.Preset); break;
                case SetCodec codec: streamer.SetCodec(codec.Codec); break;
                case SetAudio setAudio: audio.SetEnabled(setAudio.Enabled); break;
                case RequestKeyFrame: streamer.RequestKeyFrame(); break;
                case ClientInfo info: ui.ShowBanner(info.ClientName); break;
                case ClipboardText clipboard: ui.SetClipboardText(clipboard.Text); break;
                case ClipboardImage image: ui.ReceiveImageChunk(image); break;
                default: files.Handle(message); break;
            }
        }, log, cts.Token).ConfigureAwait(false);

        // Lift keys and buttons still held on the remote PC first: the service kills this process if the
        // rest of the cleanup takes too long (disposing again at the end of the scope is harmless)
        input.Dispose();
        log.Info("Helper exiting");
        return 0;
    }

    /// <summary>
    /// Handles messages until the pipe closes. One message that cannot be handled is logged and skipped: ending here
    /// would look like a crash to the service, which then drops to plain JPEG.
    /// </summary>
    internal static async Task ServeAsync(FramedConnection connection, Action<IMessage> handle, AgentLog log, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var message = await connection.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (message == null) break;

                try
                {
                    handle(message);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    log.Error($"Could not handle {message.Type}", ex);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            log.Info($"Pipe closed: {ex.Message}");
        }
    }

    private static void WatchParent(int parentProcessId, CancellationTokenSource cts, AgentLog log)
    {
        if (parentProcessId <= 0) return;
        try
        {
            var parent = Process.GetProcessById(parentProcessId);
            parent.EnableRaisingEvents = true;
            parent.Exited += (_, _) =>
            {
                log.Info("Agent process exited; stopping helper");
                cts.Cancel();
            };
            if (parent.HasExited) cts.Cancel();
        }
        catch (ArgumentException)
        {
            cts.Cancel(); // already gone
        }
    }
}

using System.Text;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol;

/// <summary>Message body = [type byte][fields]. The 4-byte length prefix is added by <see cref="FramedConnection"/>.</summary>
public static class MessageSerializer
{
    public static byte[] Serialize(IMessage message)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)message.Type);
            message.Write(writer);
        }
        return stream.ToArray();
    }

    public static IMessage Deserialize(byte[] body) => Deserialize(body, 0, body.Length);

    public static IMessage Deserialize(byte[] buffer, int offset, int count)
    {
        if (count < 1) throw new InvalidDataException("Empty message.");

        using var stream = new MemoryStream(buffer, offset, count, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var type = (MessageType)reader.ReadByte();
        try
        {
            IMessage message = Read(type, reader);
            if (stream.Position != stream.Length)
                throw new InvalidDataException($"{type} message has {stream.Length - stream.Position} unexpected trailing bytes.");
            return message;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException($"{type} message is truncated.", ex);
        }
    }

    private static IMessage Read(MessageType type, BinaryReader r) => type switch
    {
        MessageType.Hello => Hello.Read(r),
        MessageType.HelloReply => HelloReply.Read(r),
        MessageType.Auth => Auth.Read(r),
        MessageType.AuthResult => AuthResult.Read(r),
        MessageType.Ping => Ping.Read(r),
        MessageType.Pong => Pong.Read(r),
        MessageType.Disconnect => Disconnect.Read(r),
        MessageType.Status => Status.Read(r),
        MessageType.ClientInfo => ClientInfo.Read(r),
        MessageType.MonitorList => MonitorList.Read(r),
        MessageType.SelectMonitor => SelectMonitor.Read(r),
        MessageType.SetQuality => SetQuality.Read(r),
        MessageType.Frame => Frame.Read(r),
        MessageType.FrameAck => FrameAck.Read(r),
        MessageType.CursorShape => CursorShape.Read(r),
        MessageType.RequestKeyFrame => RequestKeyFrame.Read(r),
        MessageType.SetCodec => SetCodec.Read(r),
        MessageType.SetAudio => SetAudio.Read(r),
        MessageType.AudioFrame => AudioFrame.Read(r),
        MessageType.MouseInput => MouseInput.Read(r),
        MessageType.KeyInput => KeyInput.Read(r),
        MessageType.SendSas => SendSas.Read(r),
        MessageType.ClipboardText => ClipboardText.Read(r),
        MessageType.ClipboardImage => ClipboardImage.Read(r),
        MessageType.DirListRequest => DirListRequest.Read(r),
        MessageType.DirListReply => DirListReply.Read(r),
        MessageType.FileOffer => FileOffer.Read(r),
        MessageType.FileDownloadRequest => FileDownloadRequest.Read(r),
        MessageType.FileAccept => FileAccept.Read(r),
        MessageType.FileChunk => FileChunk.Read(r),
        MessageType.FileComplete => FileComplete.Read(r),
        MessageType.FileCancel => FileCancel.Read(r),
        MessageType.ClipboardUploadEntry => ClipboardUploadEntry.Read(r),
        MessageType.ClipboardUploadCommit => ClipboardUploadCommit.Read(r),
        MessageType.ClipboardUploadDone => ClipboardUploadDone.Read(r),
        MessageType.ClipboardFileList => ClipboardFileList.Read(r),
        MessageType.AgentUpdateBegin => AgentUpdateBegin.Read(r),
        MessageType.AgentUpdateChunk => AgentUpdateChunk.Read(r),
        MessageType.AgentUpdateCommit => AgentUpdateCommit.Read(r),
        MessageType.AgentUpdateStatus => AgentUpdateStatus.Read(r),
        _ => throw new InvalidDataException($"Unknown message type {(byte)type}."),
    };
}

public enum SendPriority
{
    Input = 0,
    Control = 1,
    Screen = 2,
    File = 3,
}

public static class MessagePriorities
{
    public static SendPriority For(MessageType type) => type switch
    {
        MessageType.MouseInput or MessageType.KeyInput or MessageType.SendSas => SendPriority.Input,
        MessageType.Frame => SendPriority.Screen,
        // Offer/chunks/complete (and the clipboard batch around them) share one queue so they stay in order
        MessageType.FileOffer or MessageType.FileChunk or MessageType.FileComplete
            or MessageType.ClipboardUploadEntry or MessageType.ClipboardUploadCommit or MessageType.ClipboardImage
            or MessageType.AgentUpdateBegin or MessageType.AgentUpdateChunk or MessageType.AgentUpdateCommit => SendPriority.File,
        _ => SendPriority.Control,
    };
}

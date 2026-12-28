namespace RemoteSwitcher.Protocol.Messages;

public interface IMessage
{
    MessageType Type { get; }
    void Write(BinaryWriter writer);
}

// ---------------------------------------------------------------- session

public sealed record Hello(int ProtocolVersion, string ClientName) : IMessage
{
    public MessageType Type => MessageType.Hello;
    public void Write(BinaryWriter w) { w.Write(ProtocolVersion); w.Write(ClientName); }
    internal static Hello Read(BinaryReader r) => new(r.ReadInt32(), r.ReadString());
}

public sealed record HelloReply(int ProtocolVersion, string AgentVersion, string MachineName) : IMessage
{
    public MessageType Type => MessageType.HelloReply;
    public void Write(BinaryWriter w) { w.Write(ProtocolVersion); w.Write(AgentVersion); w.Write(MachineName); }
    internal static HelloReply Read(BinaryReader r) => new(r.ReadInt32(), r.ReadString(), r.ReadString());
}

public sealed record Auth(string UserName, string Password) : IMessage
{
    public MessageType Type => MessageType.Auth;
    public void Write(BinaryWriter w) { w.Write(UserName); w.Write(Password); }
    internal static Auth Read(BinaryReader r) => new(r.ReadString(), r.ReadString());

    // Keep the password out of logs and exception messages
    public override string ToString() => $"Auth {{ UserName = {UserName} }}";
}

public sealed record AuthResult(bool Success, AuthFailure Failure, string Message, int RetryAfterSeconds) : IMessage
{
    public MessageType Type => MessageType.AuthResult;
    public void Write(BinaryWriter w) { w.Write(Success); w.Write((byte)Failure); w.Write(Message); w.Write(RetryAfterSeconds); }
    internal static AuthResult Read(BinaryReader r) => new(r.ReadBoolean(), (AuthFailure)r.ReadByte(), r.ReadString(), r.ReadInt32());
}

public sealed record Ping(long Timestamp) : IMessage
{
    public MessageType Type => MessageType.Ping;
    public void Write(BinaryWriter w) => w.Write(Timestamp);
    internal static Ping Read(BinaryReader r) => new(r.ReadInt64());
}

public sealed record Pong(long Timestamp) : IMessage
{
    public MessageType Type => MessageType.Pong;
    public void Write(BinaryWriter w) => w.Write(Timestamp);
    internal static Pong Read(BinaryReader r) => new(r.ReadInt64());
}

public sealed record Disconnect(DisconnectReason Reason, string Message) : IMessage
{
    public MessageType Type => MessageType.Disconnect;
    public void Write(BinaryWriter w) { w.Write((byte)Reason); w.Write(Message); }
    internal static Disconnect Read(BinaryReader r) => new((DisconnectReason)r.ReadByte(), r.ReadString());
}

public sealed record Status(AgentStatus Code, string Text) : IMessage
{
    public MessageType Type => MessageType.Status;
    public void Write(BinaryWriter w) { w.Write((byte)Code); w.Write(Text); }
    internal static Status Read(BinaryReader r) => new((AgentStatus)r.ReadByte(), r.ReadString());
}

/// <summary>Service → helper: who is connected (shown on the remote banner).</summary>
public sealed record ClientInfo(string ClientName) : IMessage
{
    public MessageType Type => MessageType.ClientInfo;
    public void Write(BinaryWriter w) => w.Write(ClientName);
    internal static ClientInfo Read(BinaryReader r) => new(r.ReadString());
}

// ---------------------------------------------------------------- screen

public sealed record MonitorDescriptor(int Index, string Name, int X, int Y, int Width, int Height, bool IsPrimary);

public sealed record MonitorList(IReadOnlyList<MonitorDescriptor> Monitors, int SelectedIndex) : IMessage
{
    public MessageType Type => MessageType.MonitorList;

    public void Write(BinaryWriter w)
    {
        w.Write(Monitors.Count);
        foreach (var m in Monitors)
        {
            w.Write(m.Index); w.Write(m.Name); w.Write(m.X); w.Write(m.Y); w.Write(m.Width); w.Write(m.Height); w.Write(m.IsPrimary);
        }
        w.Write(SelectedIndex);
    }

    internal static MonitorList Read(BinaryReader r)
    {
        int count = BinaryHelpers.ReadCount(r, 64);
        var list = new MonitorDescriptor[count];
        for (int i = 0; i < count; i++)
        {
            list[i] = new MonitorDescriptor(r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadBoolean());
        }
        return new MonitorList(list, r.ReadInt32());
    }

    public bool Equals(MonitorList? other) =>
        other is not null && SelectedIndex == other.SelectedIndex && Monitors.SequenceEqual(other.Monitors);

    public override int GetHashCode() => HashCode.Combine(SelectedIndex, Monitors.Count);
}

public sealed record SelectMonitor(int Index) : IMessage
{
    public MessageType Type => MessageType.SelectMonitor;
    public void Write(BinaryWriter w) => w.Write(Index);
    internal static SelectMonitor Read(BinaryReader r) => new(r.ReadInt32());
}

public sealed record SetQuality(QualityPreset Preset) : IMessage
{
    public MessageType Type => MessageType.SetQuality;
    public void Write(BinaryWriter w) => w.Write((byte)Preset);
    internal static SetQuality Read(BinaryReader r) => new((QualityPreset)r.ReadByte());
}

/// <summary>Viewer → agent: preferred screen codec. The agent falls back to JPEG when H.264 is unavailable.</summary>
public sealed record SetCodec(TileCodec Codec) : IMessage
{
    public MessageType Type => MessageType.SetCodec;
    public void Write(BinaryWriter w) => w.Write((byte)Codec);
    internal static SetCodec Read(BinaryReader r) => new((TileCodec)r.ReadByte());
}

public sealed record RequestKeyFrame() : IMessage
{
    public MessageType Type => MessageType.RequestKeyFrame;
    public void Write(BinaryWriter w) { }
    internal static RequestKeyFrame Read(BinaryReader r) => new();
}

public sealed record FrameTile(int X, int Y, int Width, int Height, TileCodec Codec, byte[] Data)
{
    public bool Equals(FrameTile? other) =>
        other is not null && X == other.X && Y == other.Y && Width == other.Width && Height == other.Height
        && Codec == other.Codec && Data.AsSpan().SequenceEqual(other.Data);

    public override int GetHashCode() => HashCode.Combine(X, Y, Width, Height, Codec, Data.Length);
}

/// <summary>
/// Changed regions of the selected monitor. Width/Height are the transmitted size, which is smaller than
/// the monitor when the quality preset scales down.
/// </summary>
public sealed record Frame(long FrameId, int Width, int Height, bool IsKeyFrame, IReadOnlyList<FrameTile> Tiles) : IMessage
{
    public MessageType Type => MessageType.Frame;

    public void Write(BinaryWriter w)
    {
        w.Write(FrameId); w.Write(Width); w.Write(Height); w.Write(IsKeyFrame);
        w.Write(Tiles.Count);
        foreach (var t in Tiles)
        {
            w.Write(t.X); w.Write(t.Y); w.Write(t.Width); w.Write(t.Height); w.Write((byte)t.Codec);
            BinaryHelpers.WriteBytes(w, t.Data);
        }
    }

    internal static Frame Read(BinaryReader r)
    {
        long id = r.ReadInt64(); int width = r.ReadInt32(); int height = r.ReadInt32(); bool key = r.ReadBoolean();
        int count = BinaryHelpers.ReadCount(r, 1_000_000);
        var tiles = new FrameTile[count];
        for (int i = 0; i < count; i++)
        {
            tiles[i] = new FrameTile(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), (TileCodec)r.ReadByte(), BinaryHelpers.ReadBytes(r));
        }
        return new Frame(id, width, height, key, tiles);
    }

    public bool Equals(Frame? other) =>
        other is not null && FrameId == other.FrameId && Width == other.Width && Height == other.Height
        && IsKeyFrame == other.IsKeyFrame && Tiles.SequenceEqual(other.Tiles);

    public override int GetHashCode() => HashCode.Combine(FrameId, Width, Height, Tiles.Count);
}

public sealed record FrameAck(long FrameId) : IMessage
{
    public MessageType Type => MessageType.FrameAck;
    public void Write(BinaryWriter w) => w.Write(FrameId);
    internal static FrameAck Read(BinaryReader r) => new(r.ReadInt64());
}

/// <summary>Cursor image as 32-bit BGRA with alpha. A 0×0 shape means the cursor is hidden.</summary>
public sealed record CursorShape(int Width, int Height, int HotX, int HotY, byte[] Bgra) : IMessage
{
    public MessageType Type => MessageType.CursorShape;
    public void Write(BinaryWriter w) { w.Write(Width); w.Write(Height); w.Write(HotX); w.Write(HotY); BinaryHelpers.WriteBytes(w, Bgra); }
    internal static CursorShape Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), BinaryHelpers.ReadBytes(r));

    public bool Equals(CursorShape? other) =>
        other is not null && Width == other.Width && Height == other.Height && HotX == other.HotX && HotY == other.HotY
        && Bgra.AsSpan().SequenceEqual(other.Bgra);

    public override int GetHashCode() => HashCode.Combine(Width, Height, HotX, HotY);
}

// ---------------------------------------------------------------- input

/// <summary>X/Y are physical pixels relative to the selected monitor's top-left corner.</summary>
public sealed record MouseInput(int X, int Y, MouseAction Action, MouseButton Button, int WheelDelta) : IMessage
{
    public MessageType Type => MessageType.MouseInput;
    public void Write(BinaryWriter w) { w.Write(X); w.Write(Y); w.Write((byte)Action); w.Write((byte)Button); w.Write(WheelDelta); }
    internal static MouseInput Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), (MouseAction)r.ReadByte(), (MouseButton)r.ReadByte(), r.ReadInt32());
}

public sealed record KeyInput(ushort VirtualKey, ushort ScanCode, KeyFlags Flags) : IMessage
{
    public MessageType Type => MessageType.KeyInput;
    public void Write(BinaryWriter w) { w.Write(VirtualKey); w.Write(ScanCode); w.Write((byte)Flags); }
    internal static KeyInput Read(BinaryReader r) => new(r.ReadUInt16(), r.ReadUInt16(), (KeyFlags)r.ReadByte());
}

public sealed record SendSas() : IMessage
{
    public MessageType Type => MessageType.SendSas;
    public void Write(BinaryWriter w) { }
    internal static SendSas Read(BinaryReader r) => new();
}

// ---------------------------------------------------------------- clipboard

public sealed record ClipboardText(string Text) : IMessage
{
    public MessageType Type => MessageType.ClipboardText;
    public void Write(BinaryWriter w) => w.Write(Text);
    internal static ClipboardText Read(BinaryReader r) => new(r.ReadString());
}

/// <summary>
/// Both ways: one piece of a copied image (PNG bytes), sent in <see cref="Files.ClipboardImages.ChunkSize"/>
/// pieces at file priority so a large image never holds up input. A viewer → agent image is answered with
/// <see cref="ClipboardUploadDone"/> (BatchId = <paramref name="Id"/>) once it is on the remote clipboard.
/// </summary>
public sealed record ClipboardImage(Guid Id, int TotalLength, int Offset, byte[] Data) : IMessage
{
    public MessageType Type => MessageType.ClipboardImage;
    public void Write(BinaryWriter w) { w.Write(Id.ToByteArray()); w.Write(TotalLength); w.Write(Offset); BinaryHelpers.WriteBytes(w, Data); }
    internal static ClipboardImage Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadInt32(), r.ReadInt32(), BinaryHelpers.ReadBytes(r));

    public bool Equals(ClipboardImage? other) => other is not null && Id == other.Id && TotalLength == other.TotalLength
        && Offset == other.Offset && Data.AsSpan().SequenceEqual(other.Data);
    public override int GetHashCode() => HashCode.Combine(Id, Offset);
}

// ---------------------------------------------------------------- audio

/// <summary>Viewer → agent: start or stop sending the remote PC's sound.</summary>
public sealed record SetAudio(bool Enabled) : IMessage
{
    public MessageType Type => MessageType.SetAudio;
    public void Write(BinaryWriter w) => w.Write(Enabled);
    internal static SetAudio Read(BinaryReader r) => new(r.ReadBoolean());
}

/// <summary>Agent → viewer: 20 ms of the remote PC's sound, Opus, 48 kHz stereo.</summary>
public sealed record AudioFrame(byte[] Opus) : IMessage
{
    public MessageType Type => MessageType.AudioFrame;
    public void Write(BinaryWriter w) => BinaryHelpers.WriteBytes(w, Opus);
    internal static AudioFrame Read(BinaryReader r) => new(BinaryHelpers.ReadBytes(r));

    public bool Equals(AudioFrame? other) => other is not null && Opus.AsSpan().SequenceEqual(other.Opus);
    public override int GetHashCode() => Opus.Length;
}

// ---------------------------------------------------------------- files

public sealed record RemoteFileEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime ModifiedUtc);

/// <summary>An empty path asks for the root list (desktop, documents, downloads, drives).</summary>
public sealed record DirListRequest(string Path) : IMessage
{
    public MessageType Type => MessageType.DirListRequest;
    public void Write(BinaryWriter w) => w.Write(Path);
    internal static DirListRequest Read(BinaryReader r) => new(r.ReadString());
}

public sealed record DirListReply(string Path, IReadOnlyList<RemoteFileEntry> Entries, string? Error) : IMessage
{
    public MessageType Type => MessageType.DirListReply;

    public void Write(BinaryWriter w)
    {
        w.Write(Path);
        w.Write(Entries.Count);
        foreach (var e in Entries)
        {
            w.Write(e.Name); w.Write(e.FullPath); w.Write(e.IsDirectory); w.Write(e.Size); w.Write(e.ModifiedUtc.Ticks);
        }
        BinaryHelpers.WriteNullableString(w, Error);
    }

    internal static DirListReply Read(BinaryReader r)
    {
        string path = r.ReadString();
        int count = BinaryHelpers.ReadCount(r, 1_000_000);
        var entries = new RemoteFileEntry[count];
        for (int i = 0; i < count; i++)
        {
            entries[i] = new RemoteFileEntry(r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadInt64(), new DateTime(r.ReadInt64(), DateTimeKind.Utc));
        }
        return new DirListReply(path, entries, BinaryHelpers.ReadNullableString(r));
    }

    public bool Equals(DirListReply? other) =>
        other is not null && Path == other.Path && Error == other.Error && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => HashCode.Combine(Path, Entries.Count, Error);
}

/// <summary>Starts a transfer: client → agent for uploads, agent → client in answer to a download request.</summary>
public sealed record FileOffer(Guid TransferId, string FileName, long Size) : IMessage
{
    public MessageType Type => MessageType.FileOffer;
    public void Write(BinaryWriter w) { w.Write(TransferId.ToByteArray()); w.Write(FileName); w.Write(Size); }
    internal static FileOffer Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadString(), r.ReadInt64());
}

public sealed record FileDownloadRequest(Guid TransferId, string RemotePath) : IMessage
{
    public MessageType Type => MessageType.FileDownloadRequest;
    public void Write(BinaryWriter w) { w.Write(TransferId.ToByteArray()); w.Write(RemotePath); }
    internal static FileDownloadRequest Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadString());
}

public sealed record FileAccept(Guid TransferId, bool Accepted, string? SavedPath, string? Error) : IMessage
{
    public MessageType Type => MessageType.FileAccept;
    public void Write(BinaryWriter w) { w.Write(TransferId.ToByteArray()); w.Write(Accepted); BinaryHelpers.WriteNullableString(w, SavedPath); BinaryHelpers.WriteNullableString(w, Error); }
    internal static FileAccept Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadBoolean(), BinaryHelpers.ReadNullableString(r), BinaryHelpers.ReadNullableString(r));
}

public sealed record FileChunk(Guid TransferId, byte[] Data) : IMessage
{
    public MessageType Type => MessageType.FileChunk;
    public void Write(BinaryWriter w) { w.Write(TransferId.ToByteArray()); BinaryHelpers.WriteBytes(w, Data); }
    internal static FileChunk Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), BinaryHelpers.ReadBytes(r));

    public bool Equals(FileChunk? other) => other is not null && TransferId == other.TransferId && Data.AsSpan().SequenceEqual(other.Data);
    public override int GetHashCode() => HashCode.Combine(TransferId, Data.Length);
}

public sealed record FileComplete(Guid TransferId) : IMessage
{
    public MessageType Type => MessageType.FileComplete;
    public void Write(BinaryWriter w) => w.Write(TransferId.ToByteArray());
    internal static FileComplete Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r));
}

public sealed record FileCancel(Guid TransferId, string Reason) : IMessage
{
    public MessageType Type => MessageType.FileCancel;
    public void Write(BinaryWriter w) { w.Write(TransferId.ToByteArray()); w.Write(Reason); }
    internal static FileCancel Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadString());
}

// ---------------------------------------------------------------- agent self-update (frozen layouts)

/// <summary>Viewer → agent: an agent installer of <paramref name="Version"/> follows in chunks.</summary>
public sealed record AgentUpdateBegin(string Version, long Size) : IMessage
{
    public MessageType Type => MessageType.AgentUpdateBegin;
    public void Write(BinaryWriter w) { w.Write(Version); w.Write(Size); }
    internal static AgentUpdateBegin Read(BinaryReader r) => new(r.ReadString(), r.ReadInt64());
}

public sealed record AgentUpdateChunk(byte[] Data) : IMessage
{
    public MessageType Type => MessageType.AgentUpdateChunk;
    public void Write(BinaryWriter w) => BinaryHelpers.WriteBytes(w, Data);
    internal static AgentUpdateChunk Read(BinaryReader r) => new(BinaryHelpers.ReadBytes(r));

    public bool Equals(AgentUpdateChunk? other) => other is not null && Data.AsSpan().SequenceEqual(other.Data);
    public override int GetHashCode() => Data.Length;
}

/// <summary>Viewer → agent: all data sent; the agent checks the SHA-256 and runs the installer silently.</summary>
public sealed record AgentUpdateCommit(byte[] Sha256) : IMessage
{
    public MessageType Type => MessageType.AgentUpdateCommit;
    public void Write(BinaryWriter w) => BinaryHelpers.WriteBytes(w, Sha256);
    internal static AgentUpdateCommit Read(BinaryReader r) => new(BinaryHelpers.ReadBytes(r));

    public bool Equals(AgentUpdateCommit? other) => other is not null && Sha256.AsSpan().SequenceEqual(other.Sha256);
    public override int GetHashCode() => Sha256.Length;
}

/// <summary>Agent → viewer: the update was refused or failed, or the installer has been started.</summary>
public sealed record AgentUpdateStatus(bool Success, string Message) : IMessage
{
    public MessageType Type => MessageType.AgentUpdateStatus;
    public void Write(BinaryWriter w) { w.Write(Success); w.Write(Message); }
    internal static AgentUpdateStatus Read(BinaryReader r) => new(r.ReadBoolean(), r.ReadString());
}

// ---------------------------------------------------------------- file clipboard (Ctrl+C / Ctrl+V of files)

/// <summary>
/// Viewer → agent: one item of files pasted from this PC, placed under the batch's staging folder at
/// <paramref name="RelativePath"/> ("folder/sub/file.txt"). A file then streams like an upload
/// (FileAccept, FileChunk…, FileComplete); a directory is only created and accepted.
/// </summary>
public sealed record ClipboardUploadEntry(Guid BatchId, Guid TransferId, string RelativePath, long Size, bool IsDirectory) : IMessage
{
    public MessageType Type => MessageType.ClipboardUploadEntry;
    public void Write(BinaryWriter w) { w.Write(BatchId.ToByteArray()); w.Write(TransferId.ToByteArray()); w.Write(RelativePath); w.Write(Size); w.Write(IsDirectory); }
    internal static ClipboardUploadEntry Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), BinaryHelpers.ReadGuid(r), r.ReadString(), r.ReadInt64(), r.ReadBoolean());
}

/// <summary>Viewer → agent: put these top-level items of the batch on the remote clipboard as copied files.</summary>
public sealed record ClipboardUploadCommit(Guid BatchId, IReadOnlyList<string> TopLevelNames) : IMessage
{
    public MessageType Type => MessageType.ClipboardUploadCommit;

    public void Write(BinaryWriter w)
    {
        w.Write(BatchId.ToByteArray());
        w.Write(TopLevelNames.Count);
        foreach (var name in TopLevelNames) w.Write(name);
    }

    internal static ClipboardUploadCommit Read(BinaryReader r)
    {
        var id = BinaryHelpers.ReadGuid(r);
        int count = BinaryHelpers.ReadCount(r, 100_000);
        var names = new string[count];
        for (int i = 0; i < count; i++) names[i] = r.ReadString();
        return new ClipboardUploadCommit(id, names);
    }

    public bool Equals(ClipboardUploadCommit? other) => other is not null && BatchId == other.BatchId && TopLevelNames.SequenceEqual(other.TopLevelNames);
    public override int GetHashCode() => HashCode.Combine(BatchId, TopLevelNames.Count);
}

/// <summary>Agent → viewer: the batch is on the remote clipboard (or why not, e.g. the staging folder is gone).</summary>
public sealed record ClipboardUploadDone(Guid BatchId, bool Success, string? Error) : IMessage
{
    public MessageType Type => MessageType.ClipboardUploadDone;
    public void Write(BinaryWriter w) { w.Write(BatchId.ToByteArray()); w.Write(Success); BinaryHelpers.WriteNullableString(w, Error); }
    internal static ClipboardUploadDone Read(BinaryReader r) => new(BinaryHelpers.ReadGuid(r), r.ReadBoolean(), BinaryHelpers.ReadNullableString(r));
}

/// <summary>An item of files copied on the remote PC; RelativePath starts with the copied item's own name.</summary>
public sealed record ClipboardFileEntry(string RelativePath, string FullPath, long Size, bool IsDirectory);

/// <summary>
/// Agent → viewer: files were copied (Ctrl+C) on the remote PC. <see cref="Skipped"/>: folders that could not be
/// read there and are left out (at most <see cref="MaxSkipped"/> named).
/// </summary>
public sealed record ClipboardFileList(Guid BatchId, IReadOnlyList<ClipboardFileEntry> Entries, bool Truncated, IReadOnlyList<string> Skipped) : IMessage
{
    public const int MaxSkipped = 50;

    public MessageType Type => MessageType.ClipboardFileList;

    public long TotalSize => Entries.Where(e => !e.IsDirectory).Sum(e => e.Size);

    public void Write(BinaryWriter w)
    {
        w.Write(BatchId.ToByteArray());
        w.Write(Entries.Count);
        foreach (var e in Entries) { w.Write(e.RelativePath); w.Write(e.FullPath); w.Write(e.Size); w.Write(e.IsDirectory); }
        w.Write(Truncated);
        int skipped = Math.Min(Skipped.Count, MaxSkipped);
        w.Write(skipped);
        for (int i = 0; i < skipped; i++) w.Write(Skipped[i]);
    }

    internal static ClipboardFileList Read(BinaryReader r)
    {
        var id = BinaryHelpers.ReadGuid(r);
        int count = BinaryHelpers.ReadCount(r, 1_000_000);
        var entries = new ClipboardFileEntry[count];
        for (int i = 0; i < count; i++) entries[i] = new ClipboardFileEntry(r.ReadString(), r.ReadString(), r.ReadInt64(), r.ReadBoolean());
        bool truncated = r.ReadBoolean();
        var skipped = new string[BinaryHelpers.ReadCount(r, MaxSkipped)];
        for (int i = 0; i < skipped.Length; i++) skipped[i] = r.ReadString();
        return new ClipboardFileList(id, entries, truncated, skipped);
    }

    public bool Equals(ClipboardFileList? other) => other is not null && BatchId == other.BatchId && Truncated == other.Truncated
        && Entries.SequenceEqual(other.Entries) && Skipped.SequenceEqual(other.Skipped);
    public override int GetHashCode() => HashCode.Combine(BatchId, Entries.Count);
}

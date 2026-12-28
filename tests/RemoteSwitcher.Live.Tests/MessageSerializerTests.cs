using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class MessageSerializerTests
{
    public static IEnumerable<object[]> AllMessages()
    {
        var id = Guid.NewGuid();
        yield return new object[] { new Hello(1, "집-PC") };
        yield return new object[] { new HelloReply(1, "1.2.3", "OFFICE") };
        yield return new object[] { new Auth(@"DOMAIN\관리자", "p@ss") };
        yield return new object[] { new AuthResult(false, AuthFailure.LockedOut, "잠김", 42) };
        yield return new object[] { new Ping(123456789) };
        yield return new object[] { new Pong(987654321) };
        yield return new object[] { new Disconnect(DisconnectReason.Replaced, "다른 곳에서 접속") };
        yield return new object[] { new Status(AgentStatus.ConsoleLocked, "잠김") };
        yield return new object[] { new ClientInfo("HOME") };
        yield return new object[] { new MonitorList(new[] { new MonitorDescriptor(0, @"\\.\DISPLAY1", -1920, 0, 1920, 1080, false), new MonitorDescriptor(1, @"\\.\DISPLAY2", 0, 0, 2560, 1440, true) }, 1) };
        yield return new object[] { new SelectMonitor(2) };
        yield return new object[] { new SetQuality(QualityPreset.Low) };
        yield return new object[] { new RequestKeyFrame() };
        yield return new object[] { new SetCodec(TileCodec.H264) };
        yield return new object[] { new SetAudio(true) };
        yield return new object[] { new AudioFrame(new byte[] { 0xFC, 1, 2 }) };
        yield return new object[] { new Frame(7, 1920, 1080, true, new[] { new FrameTile(0, 0, 64, 64, TileCodec.Jpeg, new byte[] { 1, 2, 3 }), new FrameTile(64, 0, 128, 64, TileCodec.Jpeg, Array.Empty<byte>()) }) };
        yield return new object[] { new Frame(8, 10, 10, false, Array.Empty<FrameTile>()) };
        yield return new object[] { new FrameAck(7) };
        yield return new object[] { new CursorShape(2, 1, 0, 1, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }) };
        yield return new object[] { new MouseInput(-5, 300, MouseAction.Wheel, MouseButton.None, -120) };
        yield return new object[] { new KeyInput(0x15, 0x72, KeyFlags.KeyUp | KeyFlags.Extended) };
        yield return new object[] { new SendSas() };
        yield return new object[] { new ClipboardText("안녕하세요\r\nline2") };
        yield return new object[] { new DirListRequest(@"C:\Users") };
        yield return new object[] { new DirListReply(@"C:\", new[] { new RemoteFileEntry("Windows", @"C:\Windows", true, 0, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)) }, null) };
        yield return new object[] { new DirListReply("", Array.Empty<RemoteFileEntry>(), "접근 거부") };
        yield return new object[] { new FileOffer(id, "보고서.xlsx", 1234567) };
        yield return new object[] { new FileDownloadRequest(id, @"C:\a.txt") };
        yield return new object[] { new FileAccept(id, true, @"C:\Users\u\Downloads\RemoteSwitcher\a.txt", null) };
        yield return new object[] { new FileAccept(id, false, null, "오류") };
        yield return new object[] { new FileChunk(id, new byte[] { 9, 8, 7 }) };
        yield return new object[] { new FileComplete(id) };
        yield return new object[] { new FileCancel(id, "취소") };
        yield return new object[] { new ClipboardUploadEntry(id, Guid.NewGuid(), "폴더/하위/a.txt", 42, false) };
        yield return new object[] { new ClipboardUploadEntry(id, Guid.NewGuid(), "폴더", 0, true) };
        yield return new object[] { new ClipboardUploadCommit(id, new[] { "폴더", "b.txt" }) };
        yield return new object[] { new ClipboardUploadDone(id, false, "없음") };
        yield return new object[] { new AgentUpdateBegin("1.3.0", 123456) };
        yield return new object[] { new AgentUpdateChunk(new byte[] { 1, 2, 3 }) };
        yield return new object[] { new AgentUpdateCommit(new byte[32]) };
        yield return new object[] { new AgentUpdateStatus(true, "설치 시작") };
        yield return new object[] { new ClipboardImage(id, 70_000, 65_536, new byte[] { 1, 2, 3 }) };
        yield return new object[] { new ClipboardFileList(id,new[] { new ClipboardFileEntry("폴더", @"C:\x\폴더", 0, true), new ClipboardFileEntry("폴더/a.txt", @"C:\x\폴더\a.txt", 7, false) }, true, new[] { "폴더/잠긴 폴더" }) };
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void Roundtrip_PreservesEveryField(IMessage message)
    {
        var restored = MessageSerializer.Deserialize(MessageSerializer.Serialize(message));
        Assert.Equal(message, restored);
    }

    [Fact]
    public void ClipboardFileList_SkippedFolders_SurviveTheTrip()
    {
        var list = new ClipboardFileList(Guid.NewGuid(), new[] { new ClipboardFileEntry("a", @"C:\a", 0, true) }, false, new[] { "a/잠김", "a/오프라인" });

        var restored = (ClipboardFileList)MessageSerializer.Deserialize(MessageSerializer.Serialize(list));

        Assert.Equal(new[] { "a/잠김", "a/오프라인" }, restored.Skipped);
    }

    [Fact]
    public void EveryMessageType_IsCovered()
    {
        var covered = AllMessages().Select(m => ((IMessage)m[0]).Type).ToHashSet();
        foreach (var type in Enum.GetValues<MessageType>())
        {
            Assert.Contains(type, covered);
        }
    }

    [Fact]
    public void ItemCount_LargerThanTheBody_IsRejected_BeforeAllocating()
    {
        // A tiny Frame that claims a million tiles must not allocate the tile array first
        byte[] body = MessageSerializer.Serialize(new Frame(1, 4, 4, true, Array.Empty<FrameTile>()));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(body.Length - 4), 1_000_000);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => MessageSerializer.Deserialize(body));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 256 * 1024, $"allocated {allocated:N0} bytes");
    }

    [Fact]
    public void ByteArrayLength_LargerThanTheBody_IsRejected_BeforeAllocating()
    {
        byte[] body = MessageSerializer.Serialize(new AgentUpdateChunk(Array.Empty<byte>()));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(1), 60 * 1024 * 1024);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => MessageSerializer.Deserialize(body));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 256 * 1024, $"allocated {allocated:N0} bytes");
    }

    [Fact]
    public void UnknownType_Throws()
    {
        Assert.Throws<InvalidDataException>(() => MessageSerializer.Deserialize(new byte[] { 250, 1, 2 }));
    }

    [Fact]
    public void TruncatedBody_Throws()
    {
        byte[] body = MessageSerializer.Serialize(new Hello(1, "client"));
        Assert.Throws<InvalidDataException>(() => MessageSerializer.Deserialize(body, 0, body.Length - 2));
    }

    [Fact]
    public void TrailingBytes_Throw()
    {
        byte[] body = MessageSerializer.Serialize(new Ping(1)).Append((byte)0).ToArray();
        Assert.Throws<InvalidDataException>(() => MessageSerializer.Deserialize(body));
    }

    [Fact]
    public void AuthToString_DoesNotLeakPassword()
    {
        Assert.DoesNotContain("secret", new Auth("user", "secret").ToString());
    }
}

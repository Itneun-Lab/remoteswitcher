using System.Buffers.Binary;
using System.IO.Pipes;
using RemoteSwitcher.Protocol;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Live.Tests;

public class PrioritySendQueueTests
{
    [Fact]
    public async Task HigherPriority_IsDequeuedFirst_AndFifoWithinPriority()
    {
        var queue = new PrioritySendQueue();
        queue.Enqueue(new byte[] { 1 }, SendPriority.Screen);
        queue.Enqueue(new byte[] { 2 }, SendPriority.Screen);
        queue.Enqueue(new byte[] { 3 }, SendPriority.File);
        queue.Enqueue(new byte[] { 4 }, SendPriority.Input);
        queue.Enqueue(new byte[] { 5 }, SendPriority.Control);
        queue.Enqueue(new byte[] { 6 }, SendPriority.Input);

        var order = new List<byte>();
        for (int i = 0; i < 6; i++) order.Add((await queue.DequeueAsync(CancellationToken.None))![0]);

        Assert.Equal(new byte[] { 4, 6, 5, 1, 2, 3 }, order);
    }

    [Fact]
    public async Task Complete_DrainsThenReturnsNull_AndRejectsNewItems()
    {
        var queue = new PrioritySendQueue();
        queue.Enqueue(new byte[] { 1 }, SendPriority.Control);
        queue.Complete();

        Assert.False(queue.Enqueue(new byte[] { 2 }, SendPriority.Control));
        Assert.Equal(1, (await queue.DequeueAsync(CancellationToken.None))![0]);
        Assert.Null(await queue.DequeueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FileBacklog_BlocksUntilDrained()
    {
        var queue = new PrioritySendQueue();
        queue.Enqueue(new byte[PrioritySendQueue.FileBacklogLimit], SendPriority.File);

        var wait = queue.WaitForFileCapacityAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        await queue.DequeueAsync(CancellationToken.None);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, queue.PendingFileBytes);
    }
}

public class FramedConnectionTests
{
    [Fact]
    public async Task Messages_SurviveAStreamThatDeliversOneByteAtATime()
    {
        var (server, client) = await CreatePipePairAsync();
        await using var sender = new FramedConnection(server);
        await using var receiver = new FramedConnection(new OneByteStream(client));
        sender.Start();

        var frame = new Frame(1, 4, 4, true, new[] { new FrameTile(0, 0, 4, 4, TileCodec.Jpeg, Enumerable.Range(0, 300).Select(i => (byte)i).ToArray()) });
        sender.Send(new Hello(1, "a"));
        sender.Send(frame);

        Assert.Equal(new Hello(1, "a"), await receiver.ReadAsync(CancellationToken.None));
        Assert.Equal(frame, await receiver.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OversizedLength_IsRejected()
    {
        var (server, client) = await CreatePipePairAsync();
        await using var receiver = new FramedConnection(client);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ProtocolConstants.MaxMessageSize + 1u);
        await server.WriteAsync(header);

        await Assert.ThrowsAsync<InvalidDataException>(() => receiver.ReadAsync(CancellationToken.None));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Length_AboveTheCallersLimit_IsRejected_WithoutWaitingForTheBody()
    {
        // Before sign-in only small messages are expected: a 1 MB claim must not be read (or allocated)
        var (server, client) = await CreatePipePairAsync();
        await using var receiver = new FramedConnection(client);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 1024 * 1024);
        await server.WriteAsync(header);

        var read = receiver.ReadAsync(CancellationToken.None, maxLength: 16 * 1024);

        await Assert.ThrowsAsync<InvalidDataException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Message_OfAnotherTypeThanExpected_IsRejected()
    {
        var (server, client) = await CreatePipePairAsync();
        await using var sender = new FramedConnection(server);
        await using var receiver = new FramedConnection(client);
        sender.Start();
        sender.Send(new Ping(1));

        await Assert.ThrowsAsync<InvalidDataException>(() => receiver.ReadAsync(CancellationToken.None, expected: MessageType.Hello));
    }

    [Fact]
    public async Task CleanClose_ReturnsNull()
    {
        var (server, client) = await CreatePipePairAsync();
        await using var receiver = new FramedConnection(client);
        await server.DisposeAsync();

        Assert.Null(await receiver.ReadAsync(CancellationToken.None));
    }

    internal static async Task<(Stream Server, Stream Client)> CreatePipePairAsync()
    {
        string name = "rs-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());
        return (server, client);
    }

    private sealed class OneByteStream : Stream
    {
        private readonly Stream _inner;
        public OneByteStream(Stream inner) => _inner = inner;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}

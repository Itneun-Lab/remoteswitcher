using System.Buffers.Binary;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol;

/// <summary>
/// Length-prefixed messages over a stream: [UInt32 body length][body]. One reader (the owner's read loop)
/// and one writer (the internal send loop) at a time, which SslStream and pipe streams both allow.
/// </summary>
public sealed class FramedConnection : IMessageSink, IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly PrioritySendQueue _queue = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _header = new byte[4];
    private Task _sendLoop = Task.CompletedTask;
    private int _disposed;

    public FramedConnection(Stream stream)
    {
        _stream = stream;
    }

    /// <summary>Completes when the send loop stops (connection closed or write failed).</summary>
    public Task SendCompletion => _sendLoop;

    public long PendingFileBytes => _queue.PendingFileBytes;

    public void Start()
    {
        _sendLoop = Task.Run(SendLoopAsync);
    }

    /// <returns>false when the connection is closing and the message was dropped.</returns>
    public bool Send(IMessage message)
    {
        byte[] body = MessageSerializer.Serialize(message);
        byte[] payload = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)body.Length);
        body.CopyTo(payload, 4);
        return _queue.Enqueue(payload, MessagePriorities.For(message.Type));
    }

    /// <summary>Waits until queued file data drops below the backlog limit.</summary>
    public Task WaitForFileCapacityAsync(CancellationToken cancellationToken) =>
        _queue.WaitForFileCapacityAsync(cancellationToken);

    /// <param name="maxLength">Largest body accepted; before sign-in only small messages are expected.</param>
    /// <param name="expected">When set, any other message type is rejected before it is parsed.</param>
    /// <returns>The next message, or null when the peer closed the stream cleanly.</returns>
    public async Task<IMessage?> ReadAsync(CancellationToken cancellationToken, int maxLength = ProtocolConstants.MaxMessageSize, MessageType? expected = null)
    {
        int read = await ReadFullyAsync(_header, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < _header.Length) throw new EndOfStreamException("Connection closed in the middle of a message header.");

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        if (length == 0 || length > Math.Min(maxLength, ProtocolConstants.MaxMessageSize))
            throw new InvalidDataException($"Invalid message length {length}.");

        byte[] body = new byte[length];
        read = await ReadFullyAsync(body, cancellationToken).ConfigureAwait(false);
        if (read < body.Length) throw new EndOfStreamException("Connection closed in the middle of a message.");

        if (expected is { } type && body[0] != (byte)type)
            throw new InvalidDataException($"Expected {type}, got message type {body[0]}.");
        return MessageSerializer.Deserialize(body);
    }

    /// <summary>Sends what is queued (plus an optional last message), then closes the stream.</summary>
    public async Task CloseAsync(IMessage? finalMessage = null, TimeSpan? drainTimeout = null)
    {
        if (finalMessage != null) Send(finalMessage);
        _queue.Complete();
        try
        {
            await _sendLoop.WaitAsync(drainTimeout ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { }
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Complete();
        _cts.Cancel();
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await _sendLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (true)
            {
                byte[]? payload = await _queue.DequeueAsync(_cts.Token).ConfigureAwait(false);
                if (payload == null) break;
                // No Flush: SslStream and sockets send on write, and Flush on a pipe blocks until the peer has read everything
                await _stream.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Write failures surface to the owner as a failing/closed read; stop accepting messages
        }
        finally
        {
            _queue.Complete();
        }
    }

    private async Task<int> ReadFullyAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}

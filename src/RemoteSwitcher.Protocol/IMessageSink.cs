using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.Protocol;

/// <summary>Where a component sends messages; lets file/screen logic be tested without a real connection.</summary>
public interface IMessageSink
{
    bool Send(IMessage message);

    /// <summary>Waits until queued file data drops below the backlog limit.</summary>
    Task WaitForFileCapacityAsync(CancellationToken cancellationToken);
}

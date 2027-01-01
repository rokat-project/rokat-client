namespace Rokat.Client.Core.DirectMessages;

/// <summary>Provides reliable, ordered messages for direct file data and receipts on an authorized route.</summary>
public interface IDirectFileChannel
{
    Task SendMessageAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadMessagesAsync(CancellationToken cancellationToken);
    Task WaitForRemoteCloseAsync(CancellationToken cancellationToken);
}

using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.Text;

/// <summary>Owns a channel-bound voice command, accepting upload progress and preserving its identity through publication retries.</summary>
public sealed class VoiceMessageSubmission
{
    private readonly Lock _gate = new();
    private readonly int _durationMilliseconds;
    private readonly Guid? _initialReplyToMessageId;
    private FileTransferItem? _transfer;
    private SendMessageRequest? _request;
    private long _uploadAttempt;

    public VoiceMessageSubmission(Guid channelId, Guid? replyToMessageId, TimeSpan duration)
    {
        if (channelId == Guid.Empty) throw new ArgumentException("A channel identity is required.", nameof(channelId));
        if (replyToMessageId == Guid.Empty)
            throw new ArgumentException("The reply identity is invalid.", nameof(replyToMessageId));
        if (duration <= TimeSpan.Zero || duration.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(duration));
        ChannelId = channelId;
        _initialReplyToMessageId = replyToMessageId;
        _durationMilliseconds = (int)Math.Ceiling(duration.TotalMilliseconds);
    }

    public Guid ChannelId { get; }
    public Guid ClientMessageId { get; } = Guid.NewGuid();
    public Guid? ReplyToMessageId
    {
        get
        {
            lock (_gate)
            {
                return _request is null ? _initialReplyToMessageId : _request.ReplyToMessageId;
            }
        }
    }

    public FileTransferItem? Transfer
    {
        get
        {
            lock (_gate)
            {
                return _transfer;
            }
        }
    }

    public long BeginUploadAttempt()
    {
        lock (_gate)
        {
            if (_request is not null || _transfer?.State == FileTransferState.Completed)
                throw new InvalidOperationException("The voice upload is already confirmed.");
            // An expired intent cannot be resumed. Only an explicit retry may allocate another one.
            if (_transfer?.State == FileTransferState.Cancelled) _transfer = null;
            return ++_uploadAttempt;
        }
    }

    public void ObserveTransfer(FileTransferItem transfer, long attempt)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        lock (_gate)
        {
            if (attempt != _uploadAttempt) return;
            if (_transfer is { } previous)
            {
                if (previous.TransferId != transfer.TransferId)
                    throw new InvalidOperationException("A voice command cannot change its upload source.");
                if (previous.State is FileTransferState.Completed or FileTransferState.Cancelled ||
                    _request is not null) return;
            }

            _transfer = transfer;
        }
    }

    public SendMessageRequest BeginPublication() => BeginPublication(_initialReplyToMessageId);

    /// <summary>Freezes the reply selected at send time together with the first publication request.</summary>
    public SendMessageRequest BeginPublication(Guid? replyToMessageId)
    {
        lock (_gate)
        {
            if (_request is not null) return _request;
            if (replyToMessageId == Guid.Empty)
                throw new ArgumentException("The reply identity is invalid.", nameof(replyToMessageId));
            var sourceId = _transfer?.RequireCompletedUploadId() ??
                           throw new InvalidOperationException("A voice message requires a server-confirmed upload.");
            _request = new SendMessageRequest(Guid.NewGuid(), ChannelId, ClientMessageId, null, replyToMessageId,
                Array.AsReadOnly([sourceId]), new VoiceMessageInput(_durationMilliseconds));
            return _request;
        }
    }

    public void ConfirmPublished()
    {
        lock (_gate)
        {
            if (_request is null) throw new InvalidOperationException("The voice command has not been published.");
        }
    }
}

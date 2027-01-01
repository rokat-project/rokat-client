namespace Rokat.Client.Core.Text;

/// <summary>Reconciles submitted attachments with accepted messages from this server/profile's live or history state.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly Dictionary<Guid, TextAttachmentSend> _attachmentSends = [];

    public void TrackAttachmentSend(TextAttachmentSend submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        lock (_scopeGate)
        {
            ThrowIfDisposed();
            submission.BindConfirmationContext(Context, _serverAddress);
            if (!_attachmentSends.TryAdd(submission.ClientMessageId, submission)) return;
            submission.Changed += RetireAttachmentSends;
        }

        ConfirmAttachmentSends(submission.ChannelId);
    }

    private void ConfirmAttachmentSends(Guid channelId)
    {
        List<(TextAttachmentSend Submission, MessageDto Message)>? confirmations = null;
        lock (_scopeGate)
        {
            if (_disposed || !IsReadableChannel(channelId) ||
                _attachmentSends.Values.All(submission => !(submission.ChannelId == channelId))) return;
            foreach (var message in _events.GetMessages(channelId))
            {
                if (message.AuthorId == UserId && message.ChannelId == channelId &&
                    _attachmentSends.TryGetValue(message.ClientMessageId, out var submission))
                    (confirmations ??= []).Add((submission, message));
            }
        }

        if (confirmations is null) return;
        foreach (var (submission, message) in confirmations)
            submission.ConfirmPublished(Context, _serverAddress, message);
    }

    private void RetireAttachmentSends()
    {
        lock (_scopeGate)
        {
            foreach (var submission in _attachmentSends.Values.Where(send =>
                         send.State is TextAttachmentSendState.Sent or TextAttachmentSendState.Cancelled).ToArray())
            {
                submission.Changed -= RetireAttachmentSends;
                _attachmentSends.Remove(submission.ClientMessageId);
            }
        }
    }

    private void StopTrackingAttachmentSends()
    {
        lock (_scopeGate)
        {
            foreach (var submission in _attachmentSends.Values) submission.Changed -= RetireAttachmentSends;
            _attachmentSends.Clear();
        }
    }
}

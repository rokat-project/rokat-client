using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports chat features and validates each response against the requested channel and message.</summary>
public sealed partial class HttpAppApi
{
    private const int MaximumChatFeatureResponseBytes = 8 * 1024 * 1024;

    public async Task<MessageDto> GetMessageAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var message = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1ChannelsChannelIdGuidMessagesMessageIdGuidAsync(channelId, messageId, ct),
            cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidateFeatureMessage(message, channelId, messageId);
        return message;
    }

    public async Task<SendMessageResult> CreatePollAsync(Uri serverAddress, string accessToken,
        CreatePollRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1ChannelsChannelIdGuidPollsAsync(request.ChannelId, request, ct),
            cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidateFeatureMessage(result.Message, request.ChannelId);
        if (result.Message.ClientMessageId != request.ClientMessageId || result.Message.Poll is null)
            throw new AppApiException(AppApiError.InvalidResponse);
        return result;
    }

    public async Task<PollDto> GetPollAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var poll = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) =>
                client.GetApiV1ChannelsChannelIdGuidMessagesMessageIdGuidPollAsync(channelId, messageId, ct),
            cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidatePoll(poll, messageId);
        return poll;
    }

    public async Task<PollDto> VotePollAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        VotePollRequest request, CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var poll = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1ChannelsChannelIdGuidMessagesMessageIdGuidPollVoteAsync(channelId, messageId,
                request, ct), cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidatePoll(poll, messageId);
        return poll;
    }

    public async Task<PollDto> ClosePollAsync(Uri serverAddress, string accessToken, Guid channelId, Guid messageId,
        ClosePollRequest request, CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var poll = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1ChannelsChannelIdGuidMessagesMessageIdGuidPollCloseAsync(channelId,
                messageId,
                request, ct), cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidatePoll(poll, messageId);
        return poll;
    }

    public async Task<PollVotersResponse> GetPollVotersAsync(Uri serverAddress, string accessToken, Guid channelId,
        Guid messageId, Guid optionId, int offset = 0, int limit = 50, CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var voters = await InvokeAuthenticatedAsync(serverAddress, accessToken,
                (client, ct) =>
                    client.GetApiV1ChannelsChannelIdGuidMessagesMessageIdGuidPollOptionsOptionIdGuidVotersAsync(
                        channelId, messageId, optionId, offset, limit, ct), cancellationToken,
                MaximumChatFeatureResponseBytes)
            .ConfigureAwait(false);
        if (voters.Voters is null || voters.Voters.Count > 100 || voters.NextOffset is < 0 ||
            voters.Voters.Any(x => x is null || x.UserId == Guid.Empty || x.DisplayName is null ||
                                                             x.DisplayName.Length > 128))
            throw new AppApiException(AppApiError.InvalidResponse);
        return voters;
    }

    public async Task<PinnedMessagesResponse> GetPinsAsync(Uri serverAddress, string accessToken, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var pins = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1ChannelsChannelIdGuidPinsAsync(channelId, ct), cancellationToken,
            MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidatePins(pins, channelId);
        return pins;
    }

    public async Task<PinnedMessagesResponse> SetPinAsync(Uri serverAddress, string accessToken, Guid channelId,
        Guid messageId, SetMessagePinRequest request, CancellationToken cancellationToken = default)
    {
        ValidateMessageIds(channelId, messageId);
        var pins = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1ChannelsChannelIdGuidMessagesMessageIdGuidPinAsync(channelId, messageId,
                request, ct), cancellationToken, MaximumChatFeatureResponseBytes).ConfigureAwait(false);
        ValidatePins(pins, channelId);
        return pins;
    }

    private static void ValidateFeatureMessage(MessageDto message, Guid channelId, Guid? messageId = null)
    {
        TextResponseValidator.ValidateMessage(message, channelId, messageId);
        if (message.Poll is { } poll) ValidatePoll(poll, message.MessageId);
    }

    private static void ValidatePins(PinnedMessagesResponse pins, Guid channelId)
    {
        if (pins.Messages is null || pins.Messages.Count > 10 || pins.Limit != 10)
            throw new AppApiException(AppApiError.InvalidResponse);
        foreach (var pin in pins.Messages)
        {
            if (pin is null) throw new AppApiException(AppApiError.InvalidResponse);
            ValidateFeatureMessage(pin.Message, channelId);
        }
    }

    private static string MessagePath(Guid channelId, Guid messageId)
    {
        ValidateMessageIds(channelId, messageId);
        return $"/api/v1/channels/{channelId:D}/messages/{messageId:D}";
    }

    private static void ValidateMessageIds(Guid channelId, Guid messageId)
    {
        if (channelId == Guid.Empty || messageId == Guid.Empty)
            throw new ArgumentException("Message and channel identifiers are required.");
    }

    private static void ValidatePoll(PollDto poll, Guid expectedMessageId)
    {
        if (poll is null || expectedMessageId == Guid.Empty || poll.MessageId != expectedMessageId ||
            string.IsNullOrWhiteSpace(poll.Question) || poll.Question.Length > 1000 ||
            poll.Options is null || poll.Options.Count is < 2 or > 10 ||
            poll.Options.Any(x => x is null) ||
            poll.Options.Select(x => x.OptionId).Distinct().Count() != poll.Options.Count ||
            poll.Options.Any(x =>
                x.OptionId == Guid.Empty || string.IsNullOrWhiteSpace(x.Text) || x.Text.Length > 200 ||
                x.VoteCount is < 0 || x.Percentage is < 0 or > 100) ||
            poll.Version < 1 || poll.MyBallotVersion < 0 || poll.MyOptionIds is null || poll.ParticipantCount is < 0 ||
            poll.MyOptionIds.Any(id => poll.Options.All(x => !(x.OptionId == id))) ||
            (!poll.CanViewResults && (poll.ParticipantCount.HasValue ||
                                      poll.Options.Any(x => x.VoteCount.HasValue || x.Percentage.HasValue))))
            throw new AppApiException(AppApiError.InvalidResponse);
    }
}

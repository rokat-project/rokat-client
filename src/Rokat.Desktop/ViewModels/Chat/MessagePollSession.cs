using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Applies poll responses only to the original readable message and protects personalized voter pages.</summary>
internal sealed class MessagePollSession(ITextChannelApi api, ChatReadContext context, ChannelFeatureLoads features,
    Func<ChatMessageItem, bool> current, Action<MessageDto> merge)
{
    public Task<PollDto?> VoteAsync(ChatMessageItem row, IReadOnlyList<Guid> choices, long version) =>
        MutateAsync(row, (message, token) => api.VotePollAsync(context.Address, context.AccessToken,
            message.ChannelId, message.MessageId, new VotePollRequest(Guid.NewGuid(), choices, version), token));

    public Task<PollDto?> CloseAsync(ChatMessageItem row) =>
        MutateAsync(row, (message, token) => api.ClosePollAsync(context.Address, context.AccessToken,
            message.ChannelId, message.MessageId, new ClosePollRequest(Guid.NewGuid()), token));

    private async Task<PollDto?> MutateAsync(ChatMessageItem row, Func<MessageDto, CancellationToken, Task<PollDto>> send)
    {
        if (!current(row)) return null;
        var token = features.Token;
        var poll = await send(row.Message, token);
        if (token.IsCancellationRequested || !current(row) || row.Message.Poll?.Version > poll.Version) return null;
        Apply(row, row.Message with { Poll = poll });
        return poll;
    }

    public async Task RefreshAsync(ChatMessageItem row)
    {
        if (!current(row)) return;
        var token = features.Token;
        var snapshot = await api.GetMessageAsync(context.Address, context.AccessToken, row.Message.ChannelId,
            row.Message.MessageId, token);
        if (!token.IsCancellationRequested && current(row)) Apply(row, snapshot);
    }

    private void Apply(ChatMessageItem row, MessageDto snapshot)
    {
        merge(snapshot);
        row.Update(snapshot);
    }

    public async Task<PollVotersResponse?> VotersAsync(ChatMessageItem row, Guid optionId, int offset)
    {
        if (!current(row)) return null;
        var token = features.Token;
        var access = context.AccessToken;
        var page = await api.GetPollVotersAsync(context.Address, access, row.Message.ChannelId, row.Message.MessageId,
            optionId, offset, 50, token);
        // A transport can finish after cancellation or credential replacement.
        return !token.IsCancellationRequested && token == features.Token && access == context.AccessToken && current(row)
            ? page : null;
    }
}

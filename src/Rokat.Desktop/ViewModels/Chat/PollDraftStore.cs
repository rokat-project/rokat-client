using System.Text.Json;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Retains poll forms and retry identities independently for each channel.</summary>
internal sealed class PollDraftStore
{
    private readonly Dictionary<Guid, PollDraftState> _drafts = [];

    public void Save(Guid channelId, PollDraftState state) => _drafts[channelId] = state;

    public bool IsCurrent(Guid channelId, PollDraftState state) =>
        ReferenceEquals(_drafts.GetValueOrDefault(channelId), state);

    public bool TryGet(Guid channelId, out PollDraftState state) => _drafts.TryGetValue(channelId, out state!);

    public bool Remove(Guid channelId, out PollDraftState? state) => _drafts.Remove(channelId, out state);
}

/// <summary>Keeps the retry identity with the original channel's form until publication succeeds.</summary>
internal sealed class PollDraftState(Guid channelId)
{
    private CreatePollRequest? _request;
    private string? _content;
    public long? ReplySelectionVersion { get; private set; }
    public PollDraftItem Draft { get; } = new();
    public long Revision { get; private set; }

    public void MarkChanged() => Revision++;

    public CreatePollRequest Prepare(Guid? replyId, long replyVersion)
    {
        var input = Draft.Build();
        var content = JsonSerializer.Serialize(new PollSubmissionFingerprint(input, replyId),
            RokatDesktopJsonContext.Default.PollSubmissionFingerprint);
        if (_request is not null && _content == content) return _request;
        _content = content;
        ReplySelectionVersion = replyVersion;
        return _request = new CreatePollRequest(Guid.NewGuid(), channelId, Guid.NewGuid(), input, replyId);
    }
}

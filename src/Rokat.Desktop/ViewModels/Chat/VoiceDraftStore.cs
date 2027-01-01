using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns channel bound voice drafts and releases their audio when discarded.</summary>
internal sealed class VoiceDraftStore
{
    private readonly Dictionary<Guid, VoiceDraftState> _drafts = [];

    public bool ContainsKey(Guid channel) => _drafts.ContainsKey(channel);
    public Guid[] Channels => [.. _drafts.Keys];
    public bool TryGetValue(Guid channel, out VoiceDraftState state) => _drafts.TryGetValue(channel, out state!);
    public bool Remove(Guid channel, out VoiceDraftState state) => _drafts.Remove(channel, out state!);
    public void Remove(Guid channel) => _drafts.Remove(channel);
    public void Add(Guid channel, VoiceMessageDraft draft)
    {
        if (_drafts.Remove(channel, out var previous)) previous.Draft.Dispose();
        _drafts[channel] = new VoiceDraftState(draft, channel);
    }

    public void Clear()
    {
        foreach (var state in _drafts.Values) state.Draft.Dispose();
        _drafts.Clear();
    }
}

/// <summary>Commits the checkpoint before the upload returns, dispatching only progress display to the UI.</summary>
internal sealed class VoiceUploadProgress(VoiceMessageSubmission submission, long attempt, IProgress<double> display)
    : IProgress<FileTransferItem>
{
    public void Report(FileTransferItem value)
    {
        submission.ObserveTransfer(value, attempt);
        display.Report(value.Progress);
    }
}

/// <summary>Retains the same upload and publication identities across retries of a channel-bound audio draft.</summary>
internal sealed class VoiceDraftState(VoiceMessageDraft draft, Guid channelId)
{
    public VoiceMessageDraft Draft { get; } = draft;
    public VoiceMessageSubmission Submission { get; } = new(channelId, null, draft.Duration);
    public long? ReplySelectionVersion { get; private set; }
    public Guid ClientMessageId => Submission.ClientMessageId;
    public FileTransferItem? Transfer => Submission.Transfer;

    /// <summary>Associates the original reply selection with the frozen publication across retries.</summary>
    public SendMessageRequest BeginPublication(Guid? replyId, long replyVersion)
    {
        var request = Submission.BeginPublication(replyId);
        ReplySelectionVersion ??= replyVersion;
        return request;
    }
}

using System.Collections.Specialized;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Retains active composer and editing rows across history window changes.</summary>
internal sealed class HistoryRowRetention(
    ICollection<ChatMessageItem> messages,
    Func<Guid?> selectedChannel,
    Func<ChatMessageItem?> replyTarget,
    Func<bool> isActive,
    Action<Guid, HashSet<Guid>> setProtectedMessages) : IDisposable
{
    private readonly HashSet<ChatMessageItem> _activeRows = [];
    public IEnumerable<ChatMessageItem> ActiveRows => _activeRows;
    public Dictionary<(Guid AuthorId, Guid ClientMessageId), ChatMessageItem> Retained { get; } = [];
    private readonly HashSet<Guid> _protectedHistoryMessages = [];
    private Guid? _protectedHistoryChannel;

    public void OnRowsChanged(NotifyCollectionChangedEventArgs args)
    {
        // A reply is part of the composer draft even when a cache reset removes its source row.
        if (replyTarget() is { } reply && IsProtectedRow(reply) && !messages.Contains(reply))
            Retained[(reply.Message.AuthorId, reply.Message.ClientMessageId)] = reply;
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            _activeRows.Clear();
            foreach (var row in messages.Concat(Retained.Values))
                if (row.IsEditing || row.IsBusy) _activeRows.Add(row);
        }
        else if (args.OldItems is not null)
            foreach (ChatMessageItem row in args.OldItems)
                if (_activeRows.Contains(row) && !IsTracked(row)) _activeRows.Remove(row);

        if (args.NewItems is not null)
            foreach (ChatMessageItem row in args.NewItems)
                if (row.IsEditing || row.IsBusy) _activeRows.Add(row);

        RefreshProtection();
    }

    private bool IsTracked(ChatMessageItem row) =>
        messages.Contains(row) || Retained.ContainsValue(row);

    public void OnActivityChanged(ChatMessageItem row)
    {
        if (!isActive()) return;
        if (row.IsEditing || row.IsBusy)
        {
            if (!IsTracked(row)) return;
            _activeRows.Add(row);
        }
        else if (!_activeRows.Remove(row) && !ReferenceEquals(replyTarget(), row)) return;
        RefreshProtection();
    }

    public void RefreshProtection()
    {
        if (!isActive()) return;
        ReleaseUnprotectedRows();
        var channelId = selectedChannel();
        if (_protectedHistoryChannel is { } previous && previous != channelId)
            setProtectedMessages(previous, []);
        _protectedHistoryChannel = channelId;
        _protectedHistoryMessages.Clear();
        if (channelId is not { } channel) return;
        foreach (var row in _activeRows)
            if (row.Message.ChannelId == channel) _protectedHistoryMessages.Add(row.Message.MessageId);
        if (replyTarget() is { } reply && reply.Message.ChannelId == channel)
            _protectedHistoryMessages.Add(reply.Message.MessageId);
        setProtectedMessages(channel, _protectedHistoryMessages);
    }

    private bool IsProtectedRow(ChatMessageItem row)
    {
        return row.Message.ChannelId == selectedChannel() &&
               (row.IsEditing || row.IsBusy ||
                ReferenceEquals(replyTarget(), row));
    }

    public void RetainProtectedRow(ChatMessageItem row)
    {
        if (IsProtectedRow(row))
            Retained[(row.Message.AuthorId, row.Message.ClientMessageId)] = row;
    }

    public void ReleaseUnprotectedRows()
    {
        foreach (var pair in Retained.Where(pair => !IsProtectedRow(pair.Value)).ToArray())
        {
            Retained.Remove(pair.Key);
            UntrackIfRemoved(pair.Value);
        }
    }

    private void UntrackIfRemoved(ChatMessageItem row)
    {
        if (!messages.Contains(row)) _activeRows.Remove(row);
    }

    public void ClearRetainedRows()
    {
        foreach (var row in Retained.Values) UntrackIfRemoved(row);
        Retained.Clear();
    }

    public void Dispose()
    {
        _activeRows.Clear();
        Retained.Clear();
    }
}

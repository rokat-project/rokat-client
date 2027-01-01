using System.Collections.ObjectModel;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Text;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Keeps the visible timeline stable across delivery, reaction and receipt updates.</summary>
public sealed partial class DirectMessagesViewModel
{
    private ObservableCollection<DirectMessageRow> _rows = [];
    internal DirectMessageRow? OpeningUnread { get; private set; }

    private const int BackgroundHistoryThreshold = 200;
    private readonly SemaphoreSlim _projectionGate = new(1, 1);
    private long _historyRevision;
    private bool _projectingHistory;
    private bool _positionOnUnread;
    private DirectConversation? _latestUnreadConversation;
    private HistoryLine[] _lines = [];
    private readonly Dictionary<Guid, DirectMessageRow> _rowsById = [];
    private sealed record HistoryLine(DirectChatMessage Message, string Text);

    internal void ApplyHistory(DirectConversationOverview? selection, DirectMessageHistorySnapshot snapshot,
        bool opening = false)
    {
        var revision = Interlocked.Increment(ref _historyRevision);
        var changed = _historyKey != selection?.Key;
        _projectingHistory = false;
        _latestUnreadConversation = snapshot.UnreadConversation;
        if (changed || opening)
        {
            _openingUnread = snapshot.UnreadMessageIds;
            _positionOnUnread = _openingUnread?.Count > 0;
        }
        if (!changed && _historySnapshot.HasSameMessages(snapshot))
        {
            _historySnapshot = snapshot;
            if (opening) UpdateUnreadBoundary();
            return;
        }

        if (selection is not null && snapshot.Operations is { Count: >= BackgroundHistoryThreshold })
        {
            _projectingHistory = true;
            // A new selection must never show the previous peer's rows while the projection runs.
            if (changed) PublishHistory(selection, default, []);
            UiEvent.Observe(ProjectHistoryAsync(selection.Key, snapshot, revision));
            return;
        }

        PublishHistory(selection, snapshot, ProjectLines(snapshot));
    }

    private async Task ProjectHistoryAsync(DirectConversationKey key, DirectMessageHistorySnapshot snapshot, long revision)
    {
        try
        {
            await _projectionGate.WaitAsync(_lifetime);
            try
            {
                if (!Current()) return;
                var lines = await Task.Run(() => ProjectLines(snapshot), _lifetime);
                if (!Current()) return;
                _projectingHistory = false;
                PublishHistory(Selected, snapshot, lines);
            }
            finally
            {
                _projectionGate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!Current()) return;
            _projectingHistory = false;
            _logger?.WriteSafeFailure(exception, "DirectMessageHistory");
            HistoryError = Strings.Get("DirectMessagesHistoryError");
        }

        bool Current() => !_disposed && !_lifetime.IsCancellationRequested && _visible &&
            revision == _historyRevision && Selected?.Key == key;
    }

    private static HistoryLine[] ProjectLines(DirectMessageHistorySnapshot snapshot) =>
        [.. DirectConversationHistory.Project(snapshot, string.Empty).Select(message =>
            new HistoryLine(message, snapshot.SearchIndex?.GetValueOrDefault(message.Id) ??
                SafeMarkdownRenderer.ToPlainText(message.Text)))];

    private void PublishHistory(DirectConversationOverview? selection, DirectMessageHistorySnapshot snapshot,
        HistoryLine[] lines)
    {
        var changed = _historyKey != selection?.Key;
        OnPropertyChanging(nameof(Messages));
        _historySnapshot = snapshot;
        _historyKey = selection?.Key;
        _lines = lines;
        if (changed)
        {
            _rowsById.Clear();
            OpeningUnread = null;
        }
        // Populate a fresh collection before binding it instead of announcing each initial insertion.
        if (changed || (_rows.Count == 0 && lines.Length >= BackgroundHistoryThreshold)) _rows = [];

        var ids = lines.Select(line => line.Message.Id).ToHashSet();
        var changedTargets = new HashSet<Guid>();
        var moved = false;
        for (var i = _rows.Count - 1; i >= 0; i--)
        {
            var id = _rows[i].Id;
            if (ids.Contains(id)) continue;
            _rowsById.Remove(id);
            _rows.RemoveAt(i);
            changedTargets.Add(id);
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var (message, text) = lines[i];
            if (!_rowsById.TryGetValue(message.Id, out var row))
            {
                row = new DirectMessageRow(this, message, text);
                _rowsById.Add(row.Id, row);
                _rows.Insert(i, row);
                changedTargets.Add(row.Id);
            }
            else
            {
                if (row.Text != message.Text || row.ReplyTo != message.ReplyToMessageId) changedTargets.Add(row.Id);
                row.Update(message, text);
                if (!ReferenceEquals(_rows[i], row))
                {
                    moved = true;
                    _rows.Move(_rows.IndexOf(row), i);
                }
            }
            row.ShowDaySeparator = i == 0 || _rows[i - 1].Day != row.Day;
        }
        foreach (var row in _rows)
            if (row.ReplyTo is { } id && (changedTargets.Contains(row.Id) || changedTargets.Contains(id)))
                row.UpdateReply(_rowsById.GetValueOrDefault(id));

        if (snapshot.Operations is not null && selection?.Key == Selected?.Key && ReplyingTo is { } reply &&
            (!_rowsById.TryGetValue(reply, out var target) || !target.CanChange))
            CancelReply();
        if (snapshot.Operations is not null && EditingMessage is { } editing &&
            (!_rowsById.TryGetValue(editing.Id, out var current) || !current.CanChange)) ClearEdit();
        UpdateUnreadBoundary();
        UpdateReplyPreview();
        if (changed || moved || changedTargets.Count != 0) UpdateSearchResults();
        OnPropertyChanged(nameof(Messages));
        OnPropertyChanged(nameof(ShowEmptyHistory));
    }

    private void CaptureUnreadBoundary()
    {
        if (_historyKey is null || _historyKey != Selected?.Key || _openingUnread is not null) return;
        // Compact navigation can reopen the same conversation before the latest projection finishes.
        _openingUnread = DirectConversationHistory.GetUnreadMessageIds(_latestUnreadConversation);
        _positionOnUnread = _openingUnread?.Count > 0;
        UpdateUnreadBoundary();
    }

    private void UpdateUnreadBoundary()
    {
        var first = _openingUnread is { Count: > 0 } unread
            ? _rows.FirstOrDefault(row => unread.Contains(row.Id))
            : null;
        if (!ReferenceEquals(OpeningUnread, first))
        {
            OpeningUnread?.ShowUnreadBoundary = false;
            OpeningUnread = first;
            OpeningUnread?.ShowUnreadBoundary = true;
        }
        // Live marker changes must not move a reader who has scrolled up.
        if (!_positionOnUnread || _projectingHistory) return;
        _positionOnUnread = false;
        if (first is not null) OnPropertyChanged(nameof(OpeningUnread));
    }
}

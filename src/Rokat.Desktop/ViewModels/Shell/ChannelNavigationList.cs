using System.Collections.Specialized;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Maintains channel and participant rows without resetting the scrolling viewport on presence changes.</summary>
internal sealed class ChannelNavigationList : IDisposable
{
    private static readonly ChannelNavigationHeading VoiceHeading = new(TextValue.Resource("UiVoiceRooms"));
    private static readonly ChannelNavigationHeading TemporaryHeading = new(TextValue.Resource("TemporaryRooms"));
    private readonly HashSet<VoiceChannelItem> _rooms = [];
    private readonly BatchObservableCollection<object> _rows = [];
    private readonly List<VoiceChannelItem> _fallback = [];
    private bool _refreshPending;
    private bool _disposed;

    public event Action? RefreshRequested;
    public IReadOnlyList<object> Rows => _rows;
    public IReadOnlyList<VoiceChannelItem> FallbackRooms => _fallback;
    public bool HasEntries { get; private set; }

    public void SetFallback(IEnumerable<ChannelSummary> channels, ProfileSession? profile)
    {
        _fallback.Clear();
        foreach (var summary in channels)
        {
            var room = new VoiceChannelItem(summary, profile);
            room.ClearPresence("Unavailable");
            _fallback.Add(room);
        }
    }

    public void Update(IEnumerable<ChatChannelItem> text, IReadOnlyList<VoiceChannelItem> rooms, bool showVoice)
    {
        if (_disposed) return;
        var current = rooms.ToHashSet();
        foreach (var room in _rooms.Where(room => !current.Contains(room)))
            room.Participants.CollectionChanged -= OnParticipantsChanged;
        foreach (var room in current.Where(room => !_rooms.Contains(room)))
            room.Participants.CollectionChanged += OnParticipantsChanged;
        _rooms.Clear();
        _rooms.UnionWith(current);

        var rows = new List<object>(text);
        HasEntries = rows.Count != 0 || rooms.Count != 0;
        if (showVoice) rows.Add(VoiceHeading);
        foreach (var room in rooms)
            if (!room.Summary.IsTemporary)
                AddRoom(room);
        if (rooms.Any(room => room.Summary.IsTemporary))
        {
            rows.Add(TemporaryHeading);
            foreach (var room in rooms)
                if (room.Summary.IsTemporary)
                    AddRoom(room);
        }

        Reconcile(rows);

        return;

        void AddRoom(VoiceChannelItem room)
        {
            rows.Add(room);
            rows.AddRange(room.Participants);
        }
    }

    private void Reconcile(List<object> rows)
    {
        if (_rows.SequenceEqual(rows, ReferenceEqualityComparer.Instance)) return;
        var desired = rows.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var end = _rows.Count - 1; end >= 0;)
        {
            if (desired.Contains(_rows[end]))
            {
                end--;
                continue;
            }

            var start = end;
            while (start > 0 && !desired.Contains(_rows[start - 1])) start--;
            _rows.RemoveRange(start, end - start + 1);
            end = start - 1;
        }

        // Presence can change in unrelated rooms in one snapshot. Keep the intervening realized rows.
        var retained = _rows.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < rows.Count;)
        {
            var row = rows[index];
            if (!retained.Contains(row))
            {
                var start = index;
                while (index < rows.Count && !retained.Contains(rows[index])) index++;
                _rows.InsertRange(start, rows.GetRange(start, index - start));
                continue;
            }

            if (!ReferenceEquals(_rows[index], row))
            {
                var from = index + 1;
                while (!ReferenceEquals(_rows[from], row)) from++;
                _rows.Move(from, index);
            }

            index++;
        }
    }

    private void OnParticipantsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = false;
            if (!_disposed) RefreshRequested?.Invoke();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var room in _rooms)
            room.Participants.CollectionChanged -= OnParticipantsChanged;
        _rooms.Clear();
        _fallback.Clear();
        _rows.Clear();
    }
}

/// <summary>Presents a section heading in the virtualized channel list.</summary>
public sealed record ChannelNavigationHeading(TextValue Title);

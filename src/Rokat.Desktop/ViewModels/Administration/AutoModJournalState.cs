using System.Collections.ObjectModel;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Tracks journal pages and prevents late responses from exposing revoked source content.</summary>
internal sealed class AutoModJournalState
{
    public ObservableCollection<AutoModEventDto> Events { get; } = [];
    public AutoModEventQuery? AppliedQuery { get; private set; }
    public string? NextCursor { get; private set; }
    public long SourceAccessVersion { get; private set; }
    public bool Loaded { get; private set; }
    public bool ReadFailed { get; private set; }

    /// <summary>Resolves the next page without changing the last successfully applied filter.</summary>
    public AutoModEventQuery CreateQuery(bool append, Func<AutoModEventQuery> buildQuery)
    {
        return append && AppliedQuery is { } applied ? applied with { Cursor = NextCursor } : buildQuery();
    }

    /// <summary>Applies a successful page, ignoring duplicate events and hiding stale source content.</summary>
    public void ApplyPage(AutoModEventQuery query, AutoModEventPageDto page, bool append, long sourceAccessVersion)
    {
        Loaded = true;
        ReadFailed = false;
        AppliedQuery = query;
        if (!append) Events.Clear();
        var knownIds = new HashSet<Guid>(Events.Count + page.Events.Count);
        foreach (var existing in Events) knownIds.Add(existing.Id);
        foreach (var item in page.Events)
        {
            if (knownIds.Add(item.Id))
                Events.Add(sourceAccessVersion == SourceAccessVersion ? item : HideSource(item));
        }
        NextCursor = page.NextCursor;
    }

    /// <summary>Records a failed read without discarding the previously displayed page.</summary>
    public void MarkReadFailed() => ReadFailed = true;

    /// <summary>Invalidates responses already in flight.</summary>
    public void AdvanceSourceAccessVersion() => SourceAccessVersion++;

    /// <summary>Removes source content from the visible journal.</summary>
    public void HideSources()
    {
        for (var index = 0; index < Events.Count; index++) Events[index] = HideSource(Events[index]);
    }

    /// <summary>Clears the visible journal when access is lost.</summary>
    public void ClearVisibleEvents()
    {
        Loaded = false;
        ReadFailed = false;
        Events.Clear();
        NextCursor = null;
    }

    public static AutoModEventDto HideSource(AutoModEventDto value)
    {
        return value with { Content = null, ContentHidden = true };
    }
}

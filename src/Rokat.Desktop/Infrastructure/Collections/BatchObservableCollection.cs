using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Rokat.Desktop.Infrastructure.Collections;

/// <summary>Publishes snapshots and contiguous changes without sending a notification per item.</summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Publishes a prepared snapshot with a single reset notification.</summary>
    public void ReplaceWith(IReadOnlyList<T> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (ReferenceEquals(this, snapshot)) return;

        CheckReentrancy();
        Items.Clear();
        foreach (var item in snapshot) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>Inserts a contiguous range while preserving the list's realized containers.</summary>
    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return;
        if ((uint)index > (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));

        CheckReentrancy();
        for (var offset = 0; offset < items.Count; offset++)
            Items.Insert(index + offset, items[offset]);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add, items.ToList(), index));
    }

    /// <summary>Removes a contiguous range without resetting unaffected realized containers.</summary>
    public void RemoveRange(int index, int count)
    {
        if (index < 0 || index > Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (count < 0 || count > Count - index) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;
        CheckReentrancy();
        var removed = new List<T>(count);
        for (var offset = 0; offset < count; offset++) removed.Add(Items[index + offset]);
        for (var offset = 0; offset < count; offset++) Items.RemoveAt(index);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, index));
    }
}

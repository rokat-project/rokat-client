using System.Collections.ObjectModel;

namespace Rokat.Desktop.Infrastructure.Collections;

/// <summary>Updates ordered UI collections with moves so unchanged row owners retain their controls and resources.</summary>
internal static class ObservableCollectionReconciler
{
    public static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        var next = values.ToArray();
        if (target.SequenceEqual(next)) return;
        for (var index = target.Count - 1; index >= 0; index--)
            if (!next.Contains(target[index]))
                target.RemoveAt(index);
        for (var index = 0; index < next.Length; index++)
        {
            if (index < target.Count && EqualityComparer<T>.Default.Equals(target[index], next[index])) continue;
            var existing = target.IndexOf(next[index]);
            if (existing >= 0) target.Move(existing, index);
            else target.Insert(index, next[index]);
        }
    }
}

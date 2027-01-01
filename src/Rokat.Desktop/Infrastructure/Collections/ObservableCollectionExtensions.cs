using System.Collections.ObjectModel;

namespace Rokat.Desktop.Infrastructure.Collections;

/// <summary>Provides direct replacement operations for observable UI collections.</summary>
internal static class ObservableCollectionExtensions
{
    /// <summary>Clears the collection and adds each value as it is enumerated.</summary>
    public static void ReplaceWith<T>(this ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values) target.Add(value);
    }
}

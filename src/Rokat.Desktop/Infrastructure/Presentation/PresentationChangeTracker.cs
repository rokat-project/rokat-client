using System.Reflection;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Tracks presentation property values and returns names whose rendered content changed.</summary>
internal sealed class PresentationChangeTracker
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    /// <summary>Keeps the same event identity for equal snapshots rendered by several views.</summary>
    internal static TextValue StableText(ref TextValue previous, TextValue current)
    {
        if (!TextValue.ContentEquals(previous, current)) previous = current;
        return previous;
    }

    public IEnumerable<string> ChangedProperties(object source, IEnumerable<PropertyInfo> properties)
    {
        foreach (var property in properties)
        {
            var value = property.GetValue(source);
            if (_values.TryGetValue(property.Name, out var previous) &&
                (previous is TextValue oldText && value is TextValue newText
                    ? TextValue.ContentEquals(oldText, newText)
                    : Equals(previous, value))) continue;
            _values[property.Name] = value;
            yield return property.Name;
        }
    }
}

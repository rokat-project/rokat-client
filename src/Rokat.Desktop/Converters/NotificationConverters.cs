using System.Globalization;
using Avalonia.Data.Converters;

namespace Rokat.Desktop.Converters;

/// <summary>Formats the author initial for desktop notifications and their settings preview.</summary>
public static class NotificationConverters
{
    public static FuncValueConverter<string, string> AuthorInitial { get; } = new(name =>
        string.IsNullOrWhiteSpace(name) ? "?" : StringInfo.GetNextTextElement(name).ToUpperInvariant());
}

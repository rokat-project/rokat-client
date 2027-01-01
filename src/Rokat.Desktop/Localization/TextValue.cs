namespace Rokat.Desktop.Localization;

/// <summary>Describes presentation text without resolving translations or depending on the current language.</summary>
public sealed record TextValue(
    string? ResourceKey,
    string? Literal,
    IReadOnlyList<object?> Arguments,
    string? PatternKey = null,
    string? FallbackKey = null)
{
    public static TextValue Resource(string key, params object?[] arguments)
    {
        return new TextValue(key, null, arguments);
    }

    public static TextValue Raw(string value, params object?[] arguments)
    {
        return new TextValue(null, value, arguments);
    }

    public static TextValue Date(DateTime value, string patternKey)
    {
        return new TextValue(null, null, [value], patternKey);
    }

    public static TextValue Date(DateTimeOffset value, string patternKey)
    {
        return Date(value.DateTime, patternKey);
    }

    public static TextValue Number(IFormattable value, string? format = null)
    {
        return Raw("{0" + (format is null ? "" : ":" + format) + "}", value);
    }

    public TextValue Or(string fallbackKey)
    {
        return this with { FallbackKey = fallbackKey };
    }

    public static TextValue Format(TextValue template, params object?[] arguments)
    {
        return template with { Arguments = arguments };
    }

    public static TextValue Join(string separator, IEnumerable<TextValue?> values)
    {
        var items = values.Where(value => value is not null && !IsEmpty(value)).Cast<object?>().ToArray();
        return Raw(string.Join(separator, Enumerable.Range(0, items.Length).Select(index => "{" + index + "}")), items);
    }

    public static TextValue Join(string separator, params TextValue[] values)
    {
        return Join(separator, (IEnumerable<TextValue>)values);
    }

    /// <summary>Compares formatted descriptors recursively so regenerated argument arrays do not restart unchanged UI bindings.</summary>
    public static bool ContentEquals(TextValue? left, TextValue? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.ResourceKey != right.ResourceKey || left.Literal != right.Literal ||
            left.PatternKey != right.PatternKey || left.FallbackKey != right.FallbackKey ||
            left.Arguments.Count != right.Arguments.Count) return false;
        for (var index = 0; index < left.Arguments.Count; index++)
        {
            var a = left.Arguments[index];
            var b = right.Arguments[index];
            if (a is TextValue textA && b is TextValue textB ? !ContentEquals(textA, textB) : !Equals(a, b))
                return false;
        }

        return true;
    }

    public static bool IsEmpty(TextValue? value)
    {
        return value is null || (value.ResourceKey is null &&
                                 value.PatternKey is null &&
                                 string.IsNullOrWhiteSpace(value.Literal));
    }

    public static implicit operator TextValue(string? value)
    {
        return Raw(value ?? string.Empty);
    }

    public static TextValue operator +(TextValue left, TextValue right)
    {
        return Raw("{0}{1}", left, right);
    }
}

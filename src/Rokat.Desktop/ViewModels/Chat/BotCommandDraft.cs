using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Resolves an explicitly addressed command and its arguments from the chat draft.</summary>
internal static class BotCommandDraft
{
    public static (BotCommandChoice? Choice, string Arguments, string Search) Parse(
        string value, IReadOnlyList<BotCommandCatalogEntryDto> catalog)
    {
        var text = value.TrimStart();
        var matched = catalog.Select(entry => new BotCommandChoice(entry)).Where(choice =>
            text.Equals(choice.Route, StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith(choice.Route + " ", StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = matched.Length == 1 ? matched[0] : null;
        var arguments = selected is null ? "" :
            text.Length > selected.Route.Length ? text[(selected.Route.Length + 1)..] : "";
        return (selected, arguments, selected is null ? text.TrimStart('/') : "");
    }

    public static bool SameCommand(BotCommandChoice? left, BotCommandChoice? right)
    {
        if (left?.Source == right?.Source) return true;
        if (left is null || right is null) return false;
        var a = left.Source;
        var b = right.Source;
        return a with { Command = b.Command } == b &&
               a.Command with { Parameters = b.Command.Parameters } == b.Command &&
               SameList(a.Command.Parameters, b.Command.Parameters, SameParameter);
    }

    private static bool SameParameter(BotCommandParameterDto a, BotCommandParameterDto b) =>
        a with { Choices = b.Choices, SelectionFilter = b.SelectionFilter } == b &&
        SameList(a.Choices, b.Choices, (x, y) => x.Label == y.Label && x.Value.GetRawText() == y.Value.GetRawText()) &&
        SameFilter(a.SelectionFilter, b.SelectionFilter);

    private static bool SameFilter(BotSelectionFilterDto? a, BotSelectionFilterDto? b) =>
        a == b || a is not null && b is not null && a.ExcludeBots == b.ExcludeBots &&
        SameList(a.ChannelTypes, b.ChannelTypes, (x, y) => x == y) &&
        SameList(a.AllowedIds, b.AllowedIds, (x, y) => x == y) &&
        SameList(a.RoleIds, b.RoleIds, (x, y) => x == y);

    private static bool SameList<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b, Func<T, T, bool> equal) =>
        ReferenceEquals(a, b) || a is not null && b is not null && a.Count == b.Count &&
        Enumerable.Range(0, a.Count).All(i => equal(a[i], b[i]));
}

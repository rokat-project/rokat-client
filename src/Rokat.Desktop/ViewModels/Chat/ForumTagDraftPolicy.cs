using System.Collections.ObjectModel;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Validates topic and forum tag drafts and builds the available filter options.</summary>
internal static class ForumTagDraftPolicy
{
    public static bool TryAdd(ObservableCollection<string> selection, string value, out TextValue error)
    {
        var tag = ForumTagPolicy.Normalize(value);
        error = string.Empty;
        if (!ForumTagPolicy.IsValid(tag))
        {
            error = TextValue.Resource("ForumTagInvalid");
            return false;
        }

        if (selection.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            error = TextValue.Resource("ForumTagAlreadySelected");
            return false;
        }
        if (selection.Count >= ForumTagPolicy.MaximumTopicTags)
        {
            error = TextValue.Resource("ForumTagLimit");
            return false;
        }

        selection.Add(tag);
        return true;
    }

    public static bool TryReadAvailable(string draft, out string[] tags) =>
        ForumTagPolicy.TryNormalize(draft.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            ForumTagPolicy.MaximumAvailableTags, out tags);

    public static bool TryReadTopic(IEnumerable<string> selected, string pending, out string[] tags, out TextValue error)
    {
        var values = selected.Concat(string.IsNullOrWhiteSpace(pending) ? [] : new[] { pending });
        if (ForumTagPolicy.TryNormalize(values, ForumTagPolicy.MaximumTopicTags, out tags))
        {
            error = string.Empty;
            return true;
        }

        error = TextValue.Resource(tags.Length > ForumTagPolicy.MaximumTopicTags ? "ForumTagLimit" : "ForumTagInvalid");
        return false;
    }

    public static IEnumerable<ForumTagFilterOption> FilterOptions(IEnumerable<string> available, string filter)
    {
        var hasFilter = !string.IsNullOrWhiteSpace(filter);
        yield return new ForumTagFilterOption(string.Empty, TextValue.Resource("ForumAllTags"), !hasFilter);
        var found = false;
        foreach (var tag in available)
        {
            var selected = string.Equals(tag, filter, StringComparison.OrdinalIgnoreCase);
            yield return new ForumTagFilterOption(tag, tag, selected);
            found |= selected;
        }

        if (hasFilter && !found) yield return new ForumTagFilterOption(filter, filter, true);
    }
}

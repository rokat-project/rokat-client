using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Resolves safe participant and target names for a server audit event.</summary>
public sealed class AdministrationAuditItem(AdministrationAuditDto entry, string actor, string target)
{
    public string ActionKey => entry.Action;
    public DateTimeOffset CreatedAtValue => entry.CreatedAt;
    public bool IsExpanded { get; set; }
    private IReadOnlyList<TextValue> Changes { get; } = entry.Changes?
        .Select(DescribeChange).OfType<TextValue>().ToArray() ?? [];

    public TextValue Headline => Changes.FirstOrDefault() ?? Action;
    public TextValue ActorLine => TextValue.Resource("AuditActorLine", Actor);
    public TextValue TargetLine => TextValue.Resource("AuditTargetLine", Target);
    public bool HasTarget => entry.TargetId.HasValue || !string.IsNullOrWhiteSpace(entry.TargetName);
    public bool HasMoreChanges => Changes.Count > 1;
    public TextValue OtherChanges => TextValue.Join(Environment.NewLine, Changes.Skip(1));

    private static TextValue? DescribeChange(AdministrationAuditChangeDto change)
    {
        var label = change.Field switch
        {
            "category" => "ChannelAdminUxTypeCategory",
            "name" => "UiName",
            "position" => "ChannelPosition",
            "icon" => "UiIcon",
            _ => null
        };
        if (label is null) return null;
        TextValue Value(string? value) => value is { Length: > 0 }
            ? TextValue.Raw(value)
            : TextValue.Resource(change.Field == "category" ? "RootCategory" : "ChannelIconDefault");

        return TextValue.Raw("{0} · {1} → {2}", TextValue.Resource(label), Value(change.Before), Value(change.After));
    }

    public static string ActionName(string action)
    {
        return action.Split(':')[0].Split('.').Last() switch
        {
            "RoleRemoved" => "RoleUnassigned",
            "OverwriteSet" => "ChannelRoleOverwriteChanged",
            "OverwriteDeleted" => "ChannelRoleOverwriteDeleted",
            var name => name
        };
    }

    public TextValue Action => TextValue.Resource("AdminAudit" + ActionName(entry.Action))
        .Or("AdminHistoryOtherAction");

    private bool HasActorName => !string.IsNullOrWhiteSpace(actor) && actor != entry.ActorId.ToString();

    private TextValue Actor => HasActorName
        ? TextValue.Raw(actor)
        : TextValue.Resource(entry.Action.StartsWith("Admin.", StringComparison.Ordinal)
            ? "AdminHistoryUnknownAdmin"
            : "AdminHistoryUnknownUser");

    private TextValue Target => !string.IsNullOrWhiteSpace(target) && target != entry.TargetId?.ToString()
        ? TextValue.Raw(target)
        : TextValue.Resource(TargetFallback);

    private TextValue Related => !string.IsNullOrWhiteSpace(entry.RelatedName)
        ? TextValue.Raw(entry.RelatedName)
        : TextValue.Resource("AdminHistoryUnknownRole");

    public TextValue Summary => ActionName(entry.Action) == "ServerSetupCompleted" && !HasActorName
        ? TextValue.Resource("AdminAuditServerSetupCompleted")
        : TextValue.Resource("AdminHistory" + ActionName(entry.Action), Actor, Target, Related)
            .Or("AdminHistoryOther");

    private string TargetFallback => ActionName(entry.Action) switch
    {
        var name when name.StartsWith("Role", StringComparison.Ordinal) &&
                      name is not ("RoleAssigned" or "RoleUnassigned") => "AdminHistoryUnknownRole",
        var name when name.StartsWith("ForumPost", StringComparison.Ordinal) => "AdminHistoryUnknownForumPost",
        var name when name.StartsWith("Forum", StringComparison.Ordinal) => "AdminHistoryUnknownChannel",
        var name when name.Contains("Channel", StringComparison.Ordinal) ||
                      (name.StartsWith("Voice", StringComparison.Ordinal) &&
                       name.Contains("Settings", StringComparison.Ordinal)) => "AdminHistoryUnknownChannel",
        _ => "AdminHistoryUnknownUser"
    };

    public bool Matches(string query, Func<TextValue, string>? render)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var text =
            $"{actor} {target} {entry.ActorName} {entry.TargetName} {entry.RelatedName} {entry.Action} {entry.TargetId} {entry.ActorId} " +
            (render is null ? string.Empty : $"{render(Action)} {render(Summary)} {render(CreatedAt)} " +
                $"{render(Headline)} {render(OtherChanges)}");

        var haystack = Normalize(text);
        return Normalize(query).Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(word => haystack.Contains(word, StringComparison.OrdinalIgnoreCase));

        static string Normalize(string value)
        {
            return value.Normalize(System.Text.NormalizationForm.FormKC).Replace('ё', 'е').Replace('Ё', 'Е');
        }
    }

    public TextValue ShortTime => AdministrationEventTime.Format(entry.CreatedAt);

    public TextValue CreatedAt => TextValue.Raw("{0:G}", entry.CreatedAt.ToLocalTime());
}

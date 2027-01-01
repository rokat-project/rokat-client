using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Describes moderation outcomes in the application's language instead of displaying transport enum names.</summary>
public static class AutoModPresentation
{
    public static string TriggerKey(AutoModTrigger trigger)
    {
        return trigger switch
        {
            AutoModTrigger.CustomKeywords => "AutoModCustom",
            AutoModTrigger.SimpleSpam => "AutoModSpam",
            _ => "AutoModMentions"
        };
    }

    public static string ActionKey(AutoModActionKind action)
    {
        return action switch
        {
            AutoModActionKind.Alert => "AutoModAlert",
            AutoModActionKind.Timeout => "MemberTimeoutApply",
            _ => "AutoModBlock"
        };
    }

    public static string Reason(string reason)
    {
        return Strings.Get(reason switch
        {
            "Keyword" => "AutoModWords",
            "Regex" => "AutoModRegex",
            "RepeatedText" => "AutoModRepeatedText",
            "Frequency" => "AutoModFrequency",
            "CrossChannel" => "AutoModCrossChannel",
            "RepeatedCharacters" => "AutoModRepeatedCharacters",
            "Links" => "AutoModLinkLimit",
            "MentionLimit" => "AutoModMentionLimit",
            "MassMention" => "AutoModBlockAll",
            "MentionSeries" => "AutoModMentionSeries",
            _ => "AutoModRuleCondition"
        });
    }
}

/// <summary>Presents persisted rule identity, selection and enabled state independently of the current editing draft.</summary>
public sealed record AutoModRuleRow(AutoModRuleDto Rule, bool IsSelected, bool? DraftEnabled = null)
{
    public string Name => Rule.Name;
    private TextValue TypeName => TextValue.Resource(AutoModPresentation.TriggerKey(Rule.Trigger));
    public bool IsEnabled => DraftEnabled ?? Rule.Enabled;
    public bool HasDraft => DraftEnabled.HasValue;

    public TextValue Summary => TextValue.Join(" · ", TypeName,
        TextValue.Join(", ", Rule.Actions.Select(action =>
            TextValue.Resource(AutoModPresentation.ActionKey(action.Kind)))));
}

/// <summary>Presents a journal entry without exposing raw identifiers or protected source text in the list.</summary>
public sealed record AutoModEventRow(AutoModEventDto Event, string AuthorName, bool IsSelected)
{
    public TextValue ShortTime => AdministrationEventTime.Format(Event.CreatedAt);
    public TextValue Created => TextValue.Date(Event.CreatedAt.ToLocalTime(), "FullDateTimePattern");

    public string Title => Event.Matches.Count == 0 ? AuthorName :
        string.Join(", ", Event.Matches.Select(value => value.RuleName).Distinct(StringComparer.Ordinal));

    public TextValue Summary => TextValue.Join(" · ", Event.Matches.Count == 0 ? string.Empty : TextValue.Raw(AuthorName),
        TextValue.Resource(Event.Blocked ? "AutoModEventRejected" : "AutoModEventPublished"));
}

/// <summary>Distinguishes an applied sanction from a pending or unavailable alert destination.</summary>
public sealed record AutoModActionRow(AutoModActionResultDto Action)
{
    public TextValue Name => TextValue.Resource(AutoModPresentation.ActionKey(Action.Kind));

    public TextValue Status => TextValue.Resource(Action.Status switch
    {
        "Applied" => "AutoModActionApplied",
        "Pending" => "AutoModActionPending",
        "Disabled" => "AutoModActionDisabled",
        "Unavailable" => "AutoModActionUnavailable",
        _ => "AutoModActionUnknown"
    });

    public bool IsError => Action.Status == "Unavailable";
}

/// <summary>Names the matching condition without displaying a server-internal reason code.</summary>
public sealed record AutoModMatchRow(AutoModMatchDto Match)
{
    public string RuleName => Match.RuleName;
    public string Reason => AutoModPresentation.Reason(Match.Reason);
}

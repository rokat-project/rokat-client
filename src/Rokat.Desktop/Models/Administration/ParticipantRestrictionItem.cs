using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats one active participant restriction for administrator diagnostics.</summary>
public sealed record ParticipantRestrictionItem(ParticipantRestrictionDto Value)
{
    public TextValue Kind => TextValue.Resource(Value.Kind switch
    {
        "timeout" => "UserAdminRestrictionTimeout",
        "serverMute" => "UserAdminRestrictionServerMute",
        "denyJoin" => "UserAdminRestrictionDenyJoin",
        _ => "UserAdminRestrictionUnknown"
    });

    public TextValue Channel => Value.ChannelName is { Length: > 0 } name
        ? TextValue.Resource("UiChannelLabel", name)
        : Value.ChannelId is { } channelId
            ? TextValue.Resource("UiChannelLabel", channelId.ToString("N"))
            : TextValue.Resource("UserAdminRestrictionServerWide");

    public TextValue Expiry => Value.ExpiresAt is { } expiresAt
        ? TextValue.Resource("UserAdminRestrictionExpires", expiresAt.ToLocalTime())
        : TextValue.Resource("UserAdminRestrictionNoExpiry");

    public string Reason => Value.Reason ?? string.Empty;
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
}

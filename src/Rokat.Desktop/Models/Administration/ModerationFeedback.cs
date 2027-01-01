using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Explains server-confirmed moderation refusals without exposing internal rules or dropping user input.</summary>
public static class ModerationFeedback
{
    public static TextValue ForException(Exception exception, string fallback)
    {
        if (exception is not AppApiException error) return TextValue.Resource(fallback);
        return error.ServerCode switch
        {
            "BotManagedByIntegration" => TextValue.Resource("BotManagedByIntegration"),
            ApiErrorCodes.StorageDiskLow => TextValue.Resource("AdminStorageDiskLow"),
            ApiErrorCodes.SQLiteCompactionBusy => TextValue.Resource("AdminSqliteCompactBusy"),
            ApiErrorCodes.SQLiteCompactionInsufficientSpace => TextValue.Resource("AdminSqliteCompactInsufficientSpace"),
            ApiErrorCodes.MemberTimedOut => error.RestrictedUntil is { } until
                ? TextValue.Resource("MemberTimeoutYourUntil", until.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture))
                : TextValue.Resource("MemberTimeoutYourActive"),
            ApiErrorCodes.AutoModBlocked => string.IsNullOrWhiteSpace(error.PublicExplanation)
                ? TextValue.Resource("AutoModMessageBlocked")
                : TextValue.Raw(error.PublicExplanation),
            ApiErrorCodes.AutoModUnavailable => TextValue.Resource("AutoModUnavailable"),
            ApiErrorCodes.AutoModRegexInvalid => TextValue.Resource("AutoModRegexInvalid"),
            ApiErrorCodes.AutoModInvalid => TextValue.Resource("AutoModInvalidDraft"),
            _ => error.StatusCode == 409 ? TextValue.Resource("AutoModConflict") : TextValue.Resource(fallback)
        };
    }
}

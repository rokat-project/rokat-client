namespace Rokat.Client.Core.Transport;

/// <summary>Uses the current profile session for server-confirmed moderation rules, history and member timeouts.</summary>
public interface IAutoModerationApi
{
    Task<AutoModSettingsDto> UpdateAutoModSettingsAsync(Uri address, string token,
        UpdateAutoModSettingsRequest request, CancellationToken cancellationToken = default);

    Task<AutoModCatalogDto> GetAutoModCatalogAsync(Uri address, string token,
        CancellationToken cancellationToken = default);

    Task<AutoModRulesResponse> GetAutoModRulesAsync(Uri address, string token,
        CancellationToken cancellationToken = default);

    Task<AutoModRuleDto> SaveAutoModRuleAsync(Uri address, string token, Guid? ruleId,
        AutoModRuleWriteRequest request, CancellationToken cancellationToken = default);

    Task DeleteAutoModRuleAsync(Uri address, string token, Guid ruleId, AutoModRuleDeleteRequest request,
        CancellationToken cancellationToken = default);

    Task<AutoModTestResultDto> TestAutoModAsync(Uri address, string token, AutoModTestRequest request,
        CancellationToken cancellationToken = default);

    Task<AutoModEventPageDto> GetAutoModEventsAsync(Uri address, string token, AutoModEventQuery query,
        bool export = false, CancellationToken cancellationToken = default);

    Task<AutoModEventDto> GetAutoModEventAsync(Uri address, string token, Guid eventId,
        CancellationToken cancellationToken = default);

    Task<AutoModEventDto> SetAutoModFalsePositiveAsync(Uri address, string token, Guid eventId,
        AutoModFalsePositiveRequest request, CancellationToken cancellationToken = default);

    Task<MemberTimeoutDto> GetMemberTimeoutAsync(Uri address, string token, Guid userId,
        CancellationToken cancellationToken = default);

    Task<MemberTimeoutDto> SetMemberTimeoutAsync(Uri address, string token, Guid userId,
        MemberTimeoutRequest request, CancellationToken cancellationToken = default);
}

public sealed record AutoModEventQuery(
    string? Cursor = null,
    int Limit = 30,
    Guid? UserId = null,
    Guid? RuleId = null,
    AutoModTrigger? Trigger = null,
    AutoModActionKind? Action = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null);

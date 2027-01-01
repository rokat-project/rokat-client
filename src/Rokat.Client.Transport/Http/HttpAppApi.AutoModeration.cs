using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports bounded moderation operations with the same profile credential as ordinary application requests.</summary>
public sealed partial class HttpAppApi : IAutoModerationApi
{
    private const int MaximumAutoModResponseBytes = 8 * 1024 * 1024;

    public Task<AutoModSettingsDto> UpdateAutoModSettingsAsync(Uri address, string token,
        UpdateAutoModSettingsRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.UpdateAutoModSettingsAsync(request, ct), cancellationToken,
            MaximumAutoModResponseBytes);
    }

    public Task<AutoModCatalogDto> GetAutoModCatalogAsync(Uri address, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetAutoModCatalogAsync(ct),
            cancellationToken,
            MaximumAutoModResponseBytes);
    }

    public async Task<AutoModRulesResponse> GetAutoModRulesAsync(Uri address, string token,
        CancellationToken cancellationToken = default)
    {
        var result =
            await InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetAutoModRulesAsync(ct),
                    cancellationToken, MaximumAutoModResponseBytes)
                .ConfigureAwait(false);
        if (result.Rules is null || result.Rules.Any(rule => rule.Id == Guid.Empty || rule.Version <= 0 ||
                                                                                           rule.Keywords is null || rule.RegexPatterns is null ||
                                                                                           rule.AllowList is null ||
                                                                                           rule.ExemptRoleIds is null ||
                                                                                           rule.ExemptChannelIds is null || rule.Actions is null))
            throw new AppApiException(AppApiError.InvalidResponse);
        return result;
    }

    public Task<AutoModRuleDto> SaveAutoModRuleAsync(Uri address, string token, Guid? ruleId,
        AutoModRuleWriteRequest request, CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => ruleId is { } id
                ? client.UpdateAutoModRuleAsync(request, id, ct)
                : client.CreateAutoModRuleAsync(request, ct),
            cancellationToken, MaximumAutoModResponseBytes);
    }

    public async Task DeleteAutoModRuleAsync(Uri address, string token, Guid ruleId, AutoModRuleDeleteRequest request,
        CancellationToken cancellationToken = default)
    {
        _ = await InvokeAuthenticatedAsync(address, token,
                (client, ct) => client.DeleteAutoModRuleAsync(request, ruleId, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<AutoModTestResultDto> TestAutoModAsync(Uri address, string token, AutoModTestRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token, (client, ct) => client.TestAutoModRuleAsync(request, ct),
            cancellationToken, MaximumAutoModResponseBytes);
    }

    public async Task<AutoModEventPageDto> GetAutoModEventsAsync(Uri address, string token, AutoModEventQuery query,
        bool export = false, CancellationToken cancellationToken = default)
    {
        if (query.Limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(query));
        var result = await InvokeAuthenticatedAsync(address, token, (client, ct) => export
                ? client.ExportAutoModEventsAsync(query.Cursor, query.Limit, query.UserId, query.RuleId,
                    query.Trigger, query.Action, query.From, query.To, ct)
                : client.GetAutoModEventsAsync(query.Cursor, query.Limit, query.UserId, query.RuleId,
                    query.Trigger, query.Action, query.From, query.To, ct),
            cancellationToken, MaximumAutoModResponseBytes).ConfigureAwait(false);
        if (result.Events is null) throw new AppApiException(AppApiError.InvalidResponse);
        foreach (var value in result.Events) ValidateAutoModEvent(value);
        return result;
    }

    public async Task<AutoModEventDto> GetAutoModEventAsync(Uri address, string token, Guid eventId,
        CancellationToken cancellationToken = default)
    {
        return ValidateAutoModEvent(
            await InvokeAuthenticatedAsync(address, token, (client, ct) => client.GetAutoModEventAsync(eventId, ct),
                cancellationToken, MaximumAutoModResponseBytes).ConfigureAwait(false));
    }

    public async Task<AutoModEventDto> SetAutoModFalsePositiveAsync(Uri address, string token, Guid eventId,
        AutoModFalsePositiveRequest request, CancellationToken cancellationToken = default)
    {
        return ValidateAutoModEvent(await InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.ReviewAutoModEventAsync(request, eventId, ct), cancellationToken,
            MaximumAutoModResponseBytes).ConfigureAwait(false));
    }

    private static AutoModEventDto ValidateAutoModEvent(AutoModEventDto value)
    {
        if (value.Id == Guid.Empty || value.Version < 1 || value.Matches is null || value.Actions is null ||
            value is { ContentHidden: true, Content: not null })
            throw new AppApiException(AppApiError.InvalidResponse);
        return value;
    }

    public Task<MemberTimeoutDto> GetMemberTimeoutAsync(Uri address, string token, Guid userId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.GetMemberTimeoutAsync(userId, ct), cancellationToken, MaximumAutoModResponseBytes);
    }

    public Task<MemberTimeoutDto> SetMemberTimeoutAsync(Uri address, string token, Guid userId,
        MemberTimeoutRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(address, token,
            (client, ct) => client.SetMemberTimeoutAsync(request, userId, ct), cancellationToken,
            MaximumAutoModResponseBytes);
    }
}

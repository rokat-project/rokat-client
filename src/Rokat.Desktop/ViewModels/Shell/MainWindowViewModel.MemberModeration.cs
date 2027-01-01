using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Opens role-authorized participant actions in the active server context without an administrator sign-in prompt.</summary>
public sealed partial class MainWindowViewModel
{
    internal bool CanRevokeMemberBans => AdminClient?.CanOpenSection("bans") == true;

    internal async Task<IReadOnlyList<BanDto>?> ReadActiveMemberBansAsync(Guid userId, CancellationToken token)
    {
        if (AdminClient is not { } client || !client.CanOpenSection("bans") ||
            _adminSession is not { } lifetime) return null;
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        try
        {
            var bans = await client.ExecuteAsync((api, address, accessToken, ct) =>
                api.GetAdminBansAsync(address, accessToken, ct), loading.Token);
            return ReferenceEquals(client, AdminClient) && client.CanOpenSection("bans")
                ? bans.Where(ban => ban.UserId == userId && ban.IsActive).OrderBy(ban => ban.ExpiresAt).ToArray()
                : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ReadMemberBans");
            return null;
        }
    }

    internal async Task RevokeMemberBanAsync(Guid banId)
    {
        if (AdminClient is not { } client || !client.CanOpenSection("bans") ||
            _adminSession is not { } lifetime) return;
        try
        {
            await client.ExecuteAsync((api, address, token, ct) =>
                api.RevokeAdminBanAsync(address, token, banId, new RevokeBanRequest(Guid.NewGuid()), ct),
                lifetime.Token);
            if (ReferenceEquals(client, AdminClient))
                VoiceAdminStatus = TextValue.Resource("AdminAuditBanRevoked");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "RevokeMemberBan");
            if (ReferenceEquals(client, AdminClient))
                VoiceAdminStatus = TextValue.Resource("MemberModerationFailed");
        }
    }

    internal async Task<MemberModerationContextDto?> GetMemberModerationContextAsync(Guid userId)
    {
        if (ActiveContext is not { IsConnected: true } entry) return null;
        var api = _apis.Moderation;
        var owner = HasAdminAccess ? AdminClient : null;
        try
        {
            var snapshot = owner is not null
                ? await owner.ExecuteAsync((_, address, token, ct) => api.GetMemberModerationAsync(address, token,
                    userId, true, ct), _lifetime.Token)
                : await api.GetMemberModerationAsync(entry.ServerAddress, entry.Context.SessionToken!, userId,
                    false, _lifetime.Token);
            return ReferenceEquals(ActiveContext, entry) &&
                   ReferenceEquals(owner, HasAdminAccess ? AdminClient : null)
                ? snapshot
                : null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ReadMemberModeration");
            return null;
        }
    }

    internal async Task OpenMemberModerationAsync(Guid userId, string displayName, string action,
        bool returnToAdministration = false)
    {
        if (ActiveContext is not { IsConnected: true } entry) return;
        var api = _apis.Moderation;
        if (!PrepareAdministrationEditor(returnToAdministration)) return;
        var model = new Administration.MemberModerationViewModel(api, entry, HasAdminAccess ? AdminClient : null,
            userId, displayName, action, _logger)
        { UnsavedChanges = UnsavedChanges };
        await _editors.ShowAsync(model);
    }
}

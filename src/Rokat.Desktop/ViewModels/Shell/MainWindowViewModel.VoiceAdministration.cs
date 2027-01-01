using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Media;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Loads room-specific context actions and applies voice moderation without opening an editor.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly HashSet<(Guid User, Guid Channel)> _voiceAdminOperations = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVoiceAdminPending), nameof(IsVoiceAdminError))]
    public partial TextValue VoiceAdminStatus { get; private set; } = string.Empty;

    public bool IsVoiceAdminPending => VoiceAdminStatus.ResourceKey == "UserVoiceMenuWorking";
    public bool IsVoiceAdminError => VoiceAdminStatus.ResourceKey is "UserVoiceMenuFailed" or "MemberModerationFailed"
        or "UserVoiceMenuChanged";

    internal bool CanModerateMemberVoice(Guid? channelId)
    {
        if (HasAdminAccess) return true;
        const ChannelPermission voiceModeration = ChannelPermission.MuteMembers | ChannelPermission.ModerateVoice;
        return Chat?.VoiceChannels.Any(channel =>
            (channelId is null || channel.Summary.Id == channelId) &&
            (channel.Summary.Permissions & voiceModeration) != ChannelPermission.None) == true;
    }

    [RelayCommand]
    private void DismissVoiceAdminStatus()
    {
        VoiceAdminStatus = string.Empty;
    }

    internal async Task<MemberTimeoutDto?> GetMemberTimeoutAsync(Guid userId)
    {
        if (ActiveContext is not { IsConnected: true } entry ||
            _apis.Moderation is not IAutoModerationApi api) return null;
        var owner = HasAdminAccess ? AdminClient : null;
        try
        {
            var timeout = owner is not null
                ? await owner.ExecuteAsync((_, address, token, ct) =>
                    api.GetMemberTimeoutAsync(address, token, userId, ct), _lifetime.Token)
                : await api.GetMemberTimeoutAsync(entry.ServerAddress,
                    entry.Context.SessionToken ?? throw new InvalidOperationException("The session is unavailable."),
                    userId, _lifetime.Token);
            return ReferenceEquals(ActiveContext, entry) &&
                   ReferenceEquals(owner, HasAdminAccess ? AdminClient : null)
                ? timeout
                : null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ReadMemberTimeout");
            return null;
        }
    }

    internal async Task<IReadOnlyList<AdminUserVoiceRoom>?> GetMemberVoiceRoomsAsync(
        Guid userId, string displayName, Guid? channelId, CancellationToken cancellationToken)
    {
        if (ActiveContext is not { IsConnected: true } entry) return null;
        var owner = HasAdminAccess ? AdminClient : null;
        if (owner is not null && (!owner.CanOpenSection("members") || _adminSession is null))
            return null;
        var chat = Chat;
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        try
        {
            var channels = owner is not null
                ? [.. (await owner.ExecuteAsync((api, address, token, ct) =>
                    api.GetAdministrationSnapshotAsync(address, token, ct), loading.Token)).Channels
                    .Select(channel => (channel.Id, channel.Name, channel.Position,
                        channel.Type, channel.IsArchived,
                        Permissions: ChannelPermission.None))]
                : chat?.VoiceChannels.Select(channel =>
                    (channel.Summary.Id, channel.Summary.Name, channel.Summary.Position,
                        channel.Summary.Type, channel.Summary.IsArchived,
                        channel.Summary.Permissions)).ToArray() ?? [];
            var selectedChannels = channels.Where(channel =>
                    channel is { Type: ChannelType.Voice, IsArchived: false } &&
                    (channelId is null || channel.Id == channelId) &&
                    (owner is not null || (channel.Permissions &
                        (ChannelPermission.MuteMembers | ChannelPermission.ModerateVoice)) != ChannelPermission.None))
                .OrderBy(channel => channel.Position)
                .ThenBy(channel => channel.Name, StringComparer.CurrentCulture);
            var rooms = new List<AdminUserVoiceRoom>();
            foreach (var batch in selectedChannels.Chunk(4))
            {
                var states = await Task.WhenAll(batch.Select(async channel =>
                {
                    var state = owner is not null
                        ? await owner.ExecuteAsync((api, address, token, ct) =>
                            api.GetAdminVoiceStateAsync(address, token, channel.Id, ct), loading.Token)
                        : await _apis.Media.GetVoiceChannelStateAsync(entry.ServerAddress,
                            entry.Context.SessionToken ?? throw new InvalidOperationException("The session is unavailable."),
                            channel.Id, loading.Token);
                    return new AdminUserVoiceRoom(entry, owner, userId, displayName, channel.Id, channel.Name,
                        (ChannelPermission)state.Permissions,
                        (VoiceParticipantResponse[])[.. state.Participants.Where(value => value.UserId == userId)],
                        (VoiceRestrictionResponse[])[.. state.Restrictions.Where(value => value.UserId == userId)]);
                }));
                rooms.AddRange(states.Where(room => room.Connections.Count > 0 || room.Restrictions.Count > 0));
            }

            return !loading.IsCancellationRequested && ReferenceEquals(entry, ActiveContext) &&
                   ReferenceEquals(owner, HasAdminAccess ? AdminClient : null) &&
                   ReferenceEquals(chat, Chat) ? rooms : null;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "LoadUserVoiceMenu");
            return null;
        }
    }

    internal async Task ApplyAdminUserVoiceActionAsync(AdminUserVoiceRoom room, AdminUserVoiceAction action)
    {
        var operation = (room.UserId, room.ChannelId);
        var owner = room.Owner;
        var lifetime = owner is null ? _lifetime.Token : _adminSession?.Token ?? CancellationToken.None;
        if (!IsCurrent() || owner is not null && !owner.CanOpenSection("members") ||
            lifetime == CancellationToken.None || !_voiceAdminOperations.Add(operation)) return;
        var pending = TextValue.Resource("UserVoiceMenuWorking", room.DisplayName, room.ChannelName);
        VoiceAdminStatus = pending;
        try
        {
            var state = owner is not null
                ? await owner.ExecuteAsync((api, address, token, ct) =>
                    api.GetAdminVoiceStateAsync(address, token, room.ChannelId, ct), lifetime)
                : await _apis.Media.GetVoiceChannelStateAsync(room.Context.ServerAddress,
                    room.Context.Context.SessionToken ?? throw new InvalidOperationException("The session is unavailable."),
                    room.ChannelId, lifetime);
            if (!IsCurrent()) return;
            var requests = VoiceAdminModerationPolicy.CreateRequests(action, room.ChannelId, room.UserId,
                room.Connections, room.Restrictions, state, (ChannelPermission)state.Permissions);

            if (requests.Count == 0)
            {
                VoiceAdminStatus = TextValue.Resource("UserVoiceMenuChanged");
                return;
            }

            foreach (var request in requests)
            {
                if (!IsCurrent()) return;
                if (owner is not null)
                    await owner.ExecuteAsync((api, address, token, ct) =>
                        api.ModerateAdminVoiceAsync(address, token, request, ct), lifetime);
                else
                    await _apis.Media.ModerateVoiceAsync(room.Context.ServerAddress,
                        room.Context.Context.SessionToken ?? throw new InvalidOperationException("The session is unavailable."),
                        request, lifetime);
            }
            VoiceAdminStatus = TextValue.Resource("UserVoiceMenuDone", room.DisplayName, room.ChannelName);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "UserVoiceMenuAction");
            if (IsCurrent()) VoiceAdminStatus = TextValue.Resource(
                exception is AppApiException { ServerCode: ApiErrorCodes.Conflict }
                    ? "UserVoiceMenuChanged"
                    : "UserVoiceMenuFailed");
        }
        finally
        {
            _voiceAdminOperations.Remove(operation);
            if (ReferenceEquals(VoiceAdminStatus, pending)) VoiceAdminStatus = string.Empty;
        }

        return;

        bool IsCurrent() => ReferenceEquals(room.Context, ActiveContext) &&
                            (owner is null || ReferenceEquals(owner, AdminClient));
    }
}

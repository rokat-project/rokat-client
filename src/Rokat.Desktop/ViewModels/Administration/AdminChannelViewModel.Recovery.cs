using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Reconciles conflicting or unconfirmed channel mutations while preserving independent editor drafts.</summary>
public sealed partial class AdminChannelViewModel
{
    private bool HasBasicConflict => _draftConflicts.Overlaps(
        [nameof(Name), nameof(Position), nameof(Parent), nameof(IconKey)]);

    private bool HasVoiceConflict => _draftConflicts.Overlaps(
        [nameof(ParticipantLimit), nameof(SelectedMicrophoneBitrate)]);

    private TextValue FieldConflict => TextValue.Resource("ChannelEditFieldConflict",
        TextValue.Join(", ", _draftConflicts.Select(property => property switch
        {
            nameof(Name) => TextValue.Resource("UiName"),
            nameof(IconKey) => IconLabel,
            nameof(Parent) => TextValue.Resource("ChannelAdminUxTypeCategory"),
            nameof(Position) => TextValue.Resource("ChannelPosition"),
            nameof(ParticipantLimit) => TextValue.Resource("VoiceParticipantLimit"),
            _ => TextValue.Resource("UiMicrophoneBitrate")
        })));

    private static bool NeedsChannelRefresh(Exception error) => error switch
    {
        AppApiException api => api.Code is AppApiError.Unreachable or AppApiError.Timeout or AppApiError.InvalidResponse ||
                               api.StatusCode is 404 or 409 or >= 500 || api.ServerCode is ApiErrorCodes.Conflict or ApiErrorCodes.PermissionRevisionConflict,
        HttpRequestException or TimeoutException or OperationCanceledException => true,
        _ => false
    };

    private async Task ReconcileUpdateAsync(Exception error)
    {
        try
        {
            if (await RefreshChannelAsync(refreshAccess: IsAccessReady))
            {
                IsAccessExpanded = true;
                var notice = TextValue.Resource("ChannelEditRoleUnavailable");
                Status = _draftConflicts.Count == 0 ? notice : TextValue.Join(" ", notice, FieldConflict);
                return;
            }
        }
        catch (Exception refreshError) when (!_lifetime.IsCancellationRequested)
        {
            _logger.WriteSafeFailure(refreshError, "AdminChannelUpdateRefresh");
            Status = TextValue.Resource(ChannelActionFailure(error));
            return;
        }

        if (!HasUnsavedChanges)
        {
            Status = TextValue.Resource("UiChangesSaved");
            return;
        }
        if (HasPermissionDrafts) IsAccessExpanded = true;
        Status = _draftConflicts.Count > 0 ? FieldConflict : TextValue.Resource("ChannelEditReview");
    }

    /// <summary>Returns true when a role with pending edits is no longer available on the server.</summary>
    private async Task<bool> RefreshChannelAsync(bool refreshAccess = false)
    {
        if (_channel is not { } previous) throw new InvalidOperationException("The channel is unavailable.");
        ManagedChannelDto? current;
        IReadOnlyList<RoleDto>? roles = null;
        IReadOnlyList<ChannelRoleOverwriteDto>? overwrites = null;
        if (ProfileEditor is { } profile)
        {
            if (profile.Api is not ITextChannelApi api)
                throw new InvalidOperationException("The profile channel snapshot is unavailable.");
            var snapshot = await api.GetBootstrapAsync(profile.Address, profile.ReadToken(), _lifetime.Token);
            var channel = snapshot.Channels.FirstOrDefault(item => item.Id == previous.Id);
            current = channel is null ? null : new ManagedChannelDto(channel.Id, channel.Name, channel.Type,
                channel.CategoryId, channel.Position, channel.IsArchived, channel.Version, channel.MaxParticipants,
                channel.MicrophoneBitrateKbps, channel.IsAfk, channel.IsTemporary, channel.TemporaryOwnerId,
                channel.IsAnnouncement, channel.IconKey);
            if (current is not null && refreshAccess)
            {
                var access = await profile.Api.GetAccessAsync(profile.Address, profile.ReadToken(), previous.Id,
                    _lifetime.Token);
                overwrites = access.Overwrites;
                roles = access.Roles;
            }
        }
        else
        {
            var snapshot = await _client.ExecuteAsync(
                (api, address, token, ct) => api.GetAdministrationSnapshotAsync(address, token, ct), _lifetime.Token);
            current = snapshot.Channels.FirstOrDefault(item => item.Id == previous.Id);
            if (refreshAccess) overwrites = snapshot.Overwrites;
            if (refreshAccess && HasPermissionDrafts && current is not null)
                roles = await _client.ExecuteAsync((api, address, token, ct) =>
                    api.GetAdminChannelRolesAsync(address, token, ct), _lifetime.Token);
        }

        _lifetime.Token.ThrowIfCancellationRequested();
        if (current is null || current.Version < previous.Version)
            throw new InvalidOperationException("The current channel version is unavailable.");

        // Only untouched fields follow the server. Conflicting local edits require another explicit edit.
        var roleUnavailable = false;
        var oldBitrate = SavedMicrophoneBitrate;
        _refreshingChannel = true;
        try
        {
            Rebase(nameof(Name), previous.Name, current.Name, Name.Trim(), value => Name = value);
            Rebase(nameof(Position), (int?)previous.Position, current.Position, Position, value => Position = value);
            Rebase(nameof(IconKey), previous.IconKey, current.IconKey, IconKey, value => IconKey = value);
            Rebase(nameof(Parent), previous.ParentId, current.ParentId, Parent?.Id, value =>
            {
                var option = Parents.FirstOrDefault(item => item.Id == value);
                if (option is null && value is not null)
                {
                    option = new ChannelParentOption(value, string.Empty, true);
                    Parents.Add(option);
                }
                Parent = option ?? Parents.FirstOrDefault(item => item.Id is null);
            });
            if (IsVoiceReady)
            {
                Rebase<int?>(nameof(ParticipantLimit), previous.MaxParticipants ?? 0, current.MaxParticipants ?? 0,
                    ParticipantLimit, value => ParticipantLimit = value);
                int? newBitrate = MicrophoneBitrates.Contains(current.MicrophoneBitrateKbps)
                    ? current.MicrophoneBitrateKbps : null;
                Rebase(nameof(SelectedMicrophoneBitrate), oldBitrate, newBitrate, SelectedMicrophoneBitrate,
                    value => SelectedMicrophoneBitrate = value);
            }

            _channel = current;
            if (overwrites is not null)
            {
                roleUnavailable = roles is not null && _access.DropUnavailableRoles(roles);
                _access.Rebase(current.Id, overwrites);
                if (roles is not null) SetRoles(roles);
                else ApplyRules();
            }
            _archiveRefreshRequired = false;
            IsArchiveConfirmationVisible = false;
        }
        finally
        {
            _refreshingChannel = false;
        }

        RefreshState();
        return roleUnavailable;
    }

    private void Rebase<T>(string property, T previous, T current, T draft, Action<T> update)
    {
        var comparer = EqualityComparer<T>.Default;
        if (comparer.Equals(draft, current))
            _draftConflicts.Remove(property);
        else if (comparer.Equals(draft, previous))
        {
            update(current);
            _draftConflicts.Remove(property);
        }
        else if (!comparer.Equals(previous, current))
            _draftConflicts.Add(property);
    }
}

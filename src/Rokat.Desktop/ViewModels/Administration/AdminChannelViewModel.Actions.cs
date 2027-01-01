using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Handles irreversible channel deletion separately from reversible archival.</summary>
public sealed partial class AdminChannelViewModel
{
    private Guid? _deleteRequestId;
    private long _deleteVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActionConfirmationVisible))]
    public partial bool IsDeleteConfirmationVisible { get; private set; }

    public bool IsActionConfirmationVisible => IsArchiveConfirmationVisible || IsDeleteConfirmationVisible;

    public bool ShowDelete => !IsCreating && ShowBasics && _channel switch
    {
        null or { IsAfk: true } => false,
        { IsTemporary: true } => OwnsTemporaryRoom ||
            (ProfileEditor?.Permissions ?? _client.Permissions).HasFlag(ChannelPermission.ManageChannels),
        { Type: ChannelType.Forum } => CanDeleteForum,
        { Type: ChannelType.Text or ChannelType.Voice or ChannelType.Category } => true,
        _ => false
    };

    private bool CanDeleteForum => ProfileEditor is null ||
        (ProfileEditor.Permissions & (ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory)) ==
        (ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory);

    public bool CanDelete => CanEdit && ShowDelete;
    public bool ShowChannelActions => ShowArchive || ShowDelete;
    public bool ShowActionDivider => ShowArchive && ShowDelete;

    public TextValue DeleteLabel => TextValue.Resource(IsTemporary ? "TemporaryRoomDelete" :
        IsCategory ? "ChannelAdminDeleteCategory" : _type == ChannelType.Forum ? "ForumDeleteChannel" : "ChannelAdminDelete");
    public TextValue DeleteHelp => TextValue.Resource(IsTemporary ? "TemporaryRoomDeleteHelp" :
        IsCategory ? "ChannelAdminDeleteCategoryHelp" :
        IsVoice ? IsArchived ? "ChannelAdminDeleteArchivedVoiceHelp" : "ChannelAdminDeleteVoiceHelp" :
        _type == ChannelType.Forum ? "ChannelAdminDeleteForumHelp" : "ChannelAdminDeleteTextHelp");
    public TextValue DeleteConfirmationTitle => TextValue.Resource("ChannelAdminDeleteConfirm", _channel?.Name ?? string.Empty);

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (!CanDelete || IsArchiveConfirmationVisible) return;
        _deleteRequestId ??= Guid.NewGuid();
        _deleteVersion = _channel!.Version;
        OnPropertyChanged(nameof(DeleteConfirmationTitle));
        IsDeleteConfirmationVisible = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        IsDeleteConfirmationVisible = false;
        _deleteRequestId = null;
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private Task ConfirmDeleteAsync()
    {
        if (!CanDelete || !IsDeleteConfirmationVisible || _deleteRequestId is not { } requestId) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            if (_channel is not { } channel) return;
            if (channel.Version != _deleteVersion)
            {
                CancelDelete();
                Status = TextValue.Resource("AdminConflict");
                return;
            }
            if (_archiveRefreshRequired)
            {
                CancelDelete();
                await RefreshChannelAsync();
                return;
            }
            try
            {
                if (channel.IsTemporary)
                {
                    var request = new DeleteTemporaryRoomRequest(requestId);
                    if (ProfileEditor is { } profile)
                        await profile.Api.DeleteTemporaryRoomAsync(profile.Address, profile.ReadToken(), channel.Id, request, _lifetime.Token);
                    else
                        await _client.ExecuteAsync((api, address, token, ct) =>
                            api.DeleteAdminTemporaryRoomAsync(address, token, channel.Id, request, ct), _lifetime.Token);
                }
                else if (channel.Type == ChannelType.Forum)
                {
                    var request = new DeleteForumRequest(requestId, channel.Version);
                    if (ProfileEditor is { } profile)
                        await profile.Api.DeleteForumAsync(profile.Address, profile.ReadToken(), channel.Id, request, _lifetime.Token);
                    else
                        await _client.ExecuteAsync((api, address, token, ct) =>
                            api.DeleteForumAsync(address, token, channel.Id, request, ct), _lifetime.Token);
                }
                else
                {
                    var request = new DeleteChannelRequest(requestId, channel.Version);
                    if (ProfileEditor is { } profile)
                        await profile.Api.DeleteChannelAsync(profile.Address, profile.ReadToken(), channel.Id, request, _lifetime.Token);
                    else
                        await _client.ExecuteAsync((api, address, token, ct) =>
                            api.DeleteChannelAsync(address, token, channel.Id, request, ct), _lifetime.Token);
                }
            }
            catch (AppApiException error) when (error.StatusCode == 409 && !_lifetime.IsCancellationRequested)
            {
                CancelDelete();
                _archiveRefreshRequired = true;
                await RefreshChannelAsync();
                throw;
            }

            CancelDelete();
            _access.ClearDrafts();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }, saving: true);
    }
}

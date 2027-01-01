using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Loads the optional permission and voice sections of the shared channel form.</summary>
public sealed partial class AdminChannelViewModel
{
    [ObservableProperty] public partial bool IsAccessReady { get; private set; }
    [ObservableProperty] public partial bool IsAccessExpanded { get; set; }

    public bool IsCreating => !_channelId.HasValue;
    public bool ShowAccessToggle => ShowAccess && ShowBasics;
    public bool ShowAccessPane => ShowAccess && (!ShowBasics || IsAccessExpanded);
    public TextValue AccessSummary => HasPermissionDrafts
        ? PermissionDraftHelp
        : TextValue.Resource(_access.Overwrites.Any(rule => rule.ChannelId == _channel?.Id)
            ? "ChannelAccessConfigured" : "ChannelCreationDefaultAccess");
    public bool CanLoadAccess => CanEdit && ShowAccess && !IsAccessReady;
    public bool CanCreate => !IsExisting && CanSave;

    public TextValue FooterCloseLabel => TextValue.Resource(IsCreating ? "Cancel" : "UiClose");

    partial void OnIsAccessExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowAccessPane));

    public IReadOnlyList<ChannelPermissionGroup> PermissionGroups { get; private set; } = [];

    private void BuildPermissionGroups()
    {
        PermissionGroups = (ChannelPermissionGroup[])[.. Rules
            .GroupBy(rule => rule.Permission switch
            {
                ChannelPermission.ViewChannel or ChannelPermission.ManageChannel => "UiChannels",
                ChannelPermission.Connect or ChannelPermission.Speak or ChannelPermission.StartStreams =>
                    "UiVoiceAndVideo",
                ChannelPermission.ReadForumHistory or ChannelPermission.CreateForumPosts or
                    ChannelPermission.SendForumReplies
                    or ChannelPermission.ManageForumPosts => "ChannelAdminUxTypeForum",
                _ => "UiMessages"
            })
            .Select(group => new ChannelPermissionGroup(TextValue.Resource(group.Key), (ChannelPermissionRule[])[.. group]))];
        OnPropertyChanged(nameof(PermissionGroups));
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private Task CreateAsync()
    {
        if (!CanCreate) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await CreateCoreAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    [RelayCommand(CanExecute = nameof(CanLoadAccess))]
    private Task RetryAccessAsync()
    {
        return RunAsync(LoadAccessAsync);
    }

    private async Task LoadAccessAsync()
    {
        if (!ShowAccess) return;
        IReadOnlyList<RoleDto> roles;
        if (ProfileEditor is { } profile)
        {
            if (_channel is { } channel)
            {
                var access = await profile.Api.GetAccessAsync(profile.Address, profile.ReadToken(), channel.Id,
                    _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
                _access.Overwrites = access.Overwrites;
                roles = access.Roles;
            }
            else
            {
                roles = await profile.Api.GetInitialAccessRolesAsync(profile.Address, profile.ReadToken(), _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
            }
        }
        else
        {
            roles = await _client.ExecuteAsync((api, address, session, ct) => IsExisting
                ? api.GetAdminChannelRolesAsync(address, session, ct)
                : api.GetInitialAccessRolesAsync(address, session, ct), _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
        }

        SetRoles(roles);
        IsAccessReady = true;
    }

    private void SetRoles(IReadOnlyList<RoleDto> roles)
    {
        var selection = SelectedRole?.Id ?? BuiltInRoleIds.Everyone;
        Roles.Clear();
        foreach (var role in roles.Where(role => role.Id != BuiltInRoleIds.Creator).OrderBy(role => role.Position))
            Roles.Add(role);
        SelectedRole = Roles.FirstOrDefault(role => role.Id == selection) ??
            Roles.FirstOrDefault(role => role.Id == BuiltInRoleIds.Everyone) ?? Roles.FirstOrDefault();
        ApplyRules();
    }

    private async Task LoadAdditionalSettingsAsync()
    {
        if (ShowAccess && !IsAccessReady)
            await LoadOptionalSettingsAsync(LoadAccessAsync, "AdminChannelAccessLoad",
                "ChannelAdminUxAccessUnavailable");
        if (ShowAccessToggle && !IsAccessReady) IsAccessExpanded = true;
        if (ShowVoiceSettings)
            await LoadOptionalSettingsAsync(LoadVoiceAsync, "AdminChannelVoiceLoad", "ChannelAdminUxVoiceUnavailable");
    }

    private async Task LoadOptionalSettingsAsync(Func<Task> load, string operation, string failureKey)
    {
        try
        {
            await load();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, operation);
            Status = TextValue.Resource(failureKey);
        }
    }
}

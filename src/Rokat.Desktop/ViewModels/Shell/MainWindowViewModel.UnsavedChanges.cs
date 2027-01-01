using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Checks the editors a navigation will actually close, before changing the active workspace.</summary>
public sealed partial class MainWindowViewModel
{
    private bool _waitingForSettingsSave;

    public UnsavedChangesPrompt UnsavedChanges { get; } = new();

    private IReadOnlyList<ChangedSection> PersonalChanges()
    {
        var sections = new List<ChangedSection>();
        if (HasProfileDraft) sections.Add(new ChangedSection(TextValue.Resource("UiProfile"), () => SettingsTab = "profile"));
        if (HasGameDraft) sections.Add(new ChangedSection(TextValue.Resource("SettingsGames"), () => SettingsTab = "games"));
        return sections;
    }

    private Task WaitForSettingsSavesAsync() =>
        UnsavedChangesPrompt.WaitForSavesAsync(SaveProfileSettingsCommand, SaveGameSettingsCommand,
            ProfilePasswordSettings?.SaveCommand, ProfilePasswordSettings?.RemovePasswordCommand,
            ProfileEditor?.ChooseAvatarCommand, ProfileEditor?.ChooseBannerCommand,
            ProfileEditor?.OpenAvatarEditorCommand, ProfileEditor?.OpenBannerEditorCommand,
            DeviceSettings?.RenameCommand);

    private bool DeferSettingsExit(Action resume)
    {
        if (!IsSettingsOpen) return false;
        if (_waitingForSettingsSave || UnsavedChanges.IsOpen) return true;
        var pending = WaitForSettingsSavesAsync();
        if (!pending.IsCompleted)
        {
            _waitingForSettingsSave = true;
            UiEvent.Observe(ResumeAfterSaveAsync());
            return true;
        }

        if (PersonalChanges() is not { Count: > 0 } sections) return false;
        UnsavedChanges.Request(sections, () =>
        {
            if (_lifetime.IsCancellationRequested || !IsSettingsOpen) return;
            CurrentPage = WorkspacePage.Main;
            resume();
        });
        return true;

        async Task ResumeAfterSaveAsync()
        {
            try { await pending; }
            finally { _waitingForSettingsSave = false; }
            if (!_lifetime.IsCancellationRequested && IsSettingsOpen && !DeferSettingsExit(resume)) resume();
        }
    }

    private void EndSettingsSession()
    {
        DiscardProfileSettings();
        CancelGameSettings();
        ProfilePasswordSettings?.ClearSensitiveInput();
        NetworkSettings?.ClearSensitiveInput();
        DeviceSettings?.CancelRenameCommand.Execute(null);
        FocusNetworkSection = false;
        GeneralSettings?.CancelDeleteChats();
    }

    private Task<bool> ConfirmNavigationAsync(IReadOnlyList<ChangedSection> changes, Func<bool> isCurrent) =>
        ConfirmWorkspaceExitAsync(isCurrent, changes);

    internal async Task<bool> ConfirmWorkspaceExitAsync(Func<bool>? isCurrent = null,
        IReadOnlyList<ChangedSection>? additional = null, bool leavePersonalSettings = true, object? owner = null)
    {
        if (UnsavedChanges.IsOpen || _waitingForSettingsSave) return false;
        var administration = IsAdministrationOpen || _editors.ReturnToAdministration ? Administration : null;
        var target = AdministrationTarget;
        var personal = IsSettingsOpen && leavePersonalSettings;
        var revision = _administrationOpenRevision;
        var page = CurrentPage;
        await UnsavedChangesPrompt.WaitUntilIdleAsync(() => Task.WhenAll(
            administration?.WaitForSavesAsync() ?? Task.CompletedTask, WaitForEditorSavesAsync(),
            personal ? WaitForSettingsSavesAsync() : Task.CompletedTask));
        if (!Current()) return false;
        var sections = WorkspaceChanges(leavePersonalSettings);
        if (additional is not null) sections.AddRange(additional);
        if (sections.Count > 0 && !await UnsavedChanges.ConfirmAsync(sections, owner ?? administration)) return false;
        return Current();

        bool Current() => !_lifetime.IsCancellationRequested && revision == _administrationOpenRevision && isCurrent?.Invoke() != false &&
            page == CurrentPage && ReferenceEquals(target, AdministrationTarget) &&
            ReferenceEquals(administration, IsAdministrationOpen || _editors.ReturnToAdministration ? Administration : null);
    }

    private async Task<bool> TryLeaveWorkspaceAsync(Func<bool>? isCurrent = null)
    {
        if (!await ConfirmWorkspaceExitAsync(isCurrent)) return false;
        LeaveAdministration();
        if (IsSettingsOpen) CurrentPage = WorkspacePage.Main;
        return true;
    }

    internal void LeaveAdministration()
    {
        var closeParent = IsAdministrationOpen || _editors.ReturnToAdministration;
        _editors.Reset();
        if (!closeParent) return;
        Administration?.DiscardWorkspaceChanges();
        IsAdministrationOpen = false;
        DisposeAdministrationWorkspace();
    }

    internal async Task<bool> ConfirmExitAsync()
    {
        if (UnsavedChanges.IsOpen)
        {
            _shellMessenger.Send(new ShowDesktopWindowRequest());
            return false;
        }

        await UnsavedChangesPrompt.WaitUntilIdleAsync(() => Task.WhenAll(
            WaitForSettingsSavesAsync(), Administration?.WaitForSavesAsync() ?? Task.CompletedTask,
            WaitForEditorSavesAsync(), UnsavedChangesPrompt.WaitForSavesAsync(DirectMessages?.SaveEditCommand),
            Task.WhenAll(_chats.Values.Select(chat => chat.WaitForPendingEditsAsync()))));
        if (_lifetime.IsCancellationRequested || UnsavedChanges.IsOpen) return false;
        var changes = WorkspaceChanges();
        if (DirectMessages?.HasUnsavedEdit == true || _chats.Values.Any(chat => chat.HasUnsavedMessageEdit))
            changes.Add(new ChangedSection(TextValue.Resource("UnsavedMessageEdit")));
        if (_chats.Values.Any(chat => chat.HasUnsavedForumEdit))
            changes.Add(new ChangedSection(TextValue.Resource("UnsavedForumEdit")));
        if (changes.Count == 0) return true;
        _shellMessenger.Send(new ShowDesktopWindowRequest());
        return await UnsavedChanges.ConfirmAsync(changes);
    }

    private List<ChangedSection> WorkspaceChanges(bool leavePersonalSettings = true)
    {
        var changes = new List<ChangedSection>();
        if (IsSettingsOpen && leavePersonalSettings) changes.AddRange(PersonalChanges());
        if (Administration is { } administration && (IsAdministrationOpen || _editors.ReturnToAdministration))
            changes.AddRange(administration.ChangedSections.Select(section =>
                IsAdministrationOpen ? section : new ChangedSection(section.Name)));
        if (AdministrationTarget is IAdministrationEditor { UnsavedSection: { } title })
            changes.Add(new ChangedSection(title));
        return changes;
    }

    private Task WaitForEditorSavesAsync() => AdministrationTarget switch
    {
        AdminChannelViewModel channel => UnsavedChangesPrompt.WaitForSavesAsync(channel.SaveAllCommand, channel.CreateCommand),
        AdminUserViewModel user => UnsavedChangesPrompt.WaitForSavesAsync(user.SaveRolesCommand, user.BanCommand, user.KickCommand),
        MemberModerationViewModel member => UnsavedChangesPrompt.WaitForSavesAsync(member.ApplyCommand),
        _ => Task.CompletedTask
    };
}

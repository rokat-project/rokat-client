using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.Models.Voice;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Shows the selected voice room beside the existing channel navigation and voice controls.</summary>
public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChannelConversation), nameof(ShowVoiceRoomWorkspace))]
    public partial VoiceChannelItem? SelectedVoiceRoom { get; private set; }

    public bool ShowVoiceRoomWorkspace => !IsFullPageOpen && SelectedVoiceRoom is not null && HasChat && !IsDirectMessagesOpen && !IsNewsOpen;

    public bool ShowVoiceErrorBanner => !ShowVoiceRoomWorkspace || IsChatCovered ||
        !TextValue.ContentEquals(SelectedVoiceRoom?.JoinError, Voice?.ErrorText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceRoomReturnLabel), nameof(CompactRoomLabel))]
    public partial string? VoiceRoomReturnName { get; private set; }

    public TextValue VoiceRoomReturnLabel => VoiceRoomReturnName is { } name
        ? TextValue.Resource("VoiceRoomReturn", name)
        : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveSpeakerLabel), nameof(CompactRoomLabel))]
    private partial string? ActiveSpeakerName { get; set; }

    public TextValue ActiveSpeakerLabel => ActiveSpeakerName is { } name
        ? TextValue.Resource("VoiceRoomSpeakerName", name)
        : string.Empty;

    public TextValue CompactRoomLabel => ActiveSpeakerName is null ? VoiceRoomReturnLabel : ActiveSpeakerLabel;

    [RelayCommand]
    private void ReturnToVoiceRoom()
    {
        if (Voice is not { HasVoice: true, CurrentVoiceChannelId: { } id } voice ||
            ActiveContext is not { } context || voice.CurrentVoiceServer != context.Key) return;

        InvalidateContentLinkNavigation();
        OpenVoiceRoomWorkspace(id);
    }

    partial void OnSelectedVoiceRoomChanged(VoiceChannelItem? oldValue, VoiceChannelItem? newValue)
    {
        oldValue?.SetWorkspaceSelected(false);
        newValue?.SetWorkspaceSelected(true);
    }

    private void OpenVoiceRoomWorkspace(Guid channelId)
    {
        var room = VoiceNavigationChannels.FirstOrDefault(item => item.Summary.Id == channelId && !item.Summary.IsArchived);
        if (room is not null) ShowChannelWorkspace(room);
    }

    /// <summary>Returns to the server conversation without leaving the active voice room.</summary>
    internal void ReturnToServer()
    {
        if (DeferSettingsExit(ReturnToServer)) return;
        InvalidateContentLinkNavigation();
        ShowChannelWorkspace(null);
    }

    private void ShowChannelWorkspace(VoiceChannelItem? room)
    {
        if (DeferSettingsExit(() => ShowChannelWorkspace(room))) return;
        SelectedVoiceRoom = room;
        IsNewsOpen = false;
        CloseDirectMessagesWorkspace();
        CurrentPage = WorkspacePage.Main;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenTextChannelAsync(ChatChannelItem? channel)
    {
        if (Chat is not { } chat || channel?.IsSelectable != true || UnsavedChanges.IsOpen ||
            !chat.Channels.Any(item => item.Summary.Id == channel.Summary.Id && item.IsSelectable)) return;
        var generation = BeginContentLinkNavigation();
        if (!await chat.ActivateChannelAsync(channel.Summary.Id, () => ReferenceEquals(chat, Chat) &&
                generation == _contentLinkNavigationGeneration, ConfirmNavigationAsync, _lifetime.Token)) return;
        LeaveAdministration();
        CurrentPage = WorkspacePage.Main;
        ShowChannelWorkspace(null);
        Voice?.Video?.MinimizeExpandedViewer();
    }
}

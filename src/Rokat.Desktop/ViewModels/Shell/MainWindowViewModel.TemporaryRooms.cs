using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Coordinates temporary-room access while keeping form state in its own short-lived model.</summary>
public sealed partial class MainWindowViewModel
{
    [ObservableProperty] public partial bool IsTemporaryRoomFormOpen { get; set; }
    [ObservableProperty] public partial TemporaryRoomCreateViewModel? TemporaryRoomCreateForm { get; private set; }

    public bool CanCreateTemporaryRooms => ActiveContext?.IsConnected == true &&
                                           Chat?.CanCreateTemporaryRooms == true && Voice is not null;

    [RelayCommand]
    private void OpenTemporaryRoomForm()
    {
        if (!CanCreateTemporaryRooms || IsTemporaryRoomFormOpen) return;
        TemporaryRoomCreateForm?.Dispose();
        var initialName = LocalizationService.Current.Render(TextValue.Resource("TemporaryRoomDefaultName", SelfDisplayName));
        TemporaryRoomCreateForm = new TemporaryRoomCreateViewModel(initialName,
            CanCreateTemporaryRoom,
            CreateTemporaryRoomAsync,
            () => IsTemporaryRoomFormOpen = false);
        IsTemporaryRoomFormOpen = true;
    }

    public void CloseTemporaryRoomForm(TemporaryRoomCreateViewModel form)
    {
        if (!ReferenceEquals(TemporaryRoomCreateForm, form))
        {
            form.Dispose();
            return;
        }

        TemporaryRoomCreateForm = null;
        form.Dispose();
    }

    partial void OnIsTemporaryRoomFormOpenChanged(bool value)
    {
        if (!value && TemporaryRoomCreateForm is { } form) CloseTemporaryRoomForm(form);
    }

    private bool CanCreateTemporaryRoom()
    {
        return CanCreateTemporaryRooms && Voice?.Busy != true;
    }

    private async Task<(bool Created, TextValue Error)> CreateTemporaryRoomAsync(string name,
        CancellationToken cancellationToken)
    {
        if (!CanCreateTemporaryRoom() || Voice is not { } voice || ActiveContext is not { } entry ||
            Chat is not { } chat)
            return (false, string.Empty);

        var created = await voice.CreateTemporaryRoomAsync(entry, name, cancellationToken).ConfigureAwait(true);
        if (cancellationToken.IsCancellationRequested || ActiveContext != entry || !ReferenceEquals(Chat, chat))
            return (false, string.Empty);
        if (created is null) return (false, voice.ErrorText);

        if (TemporaryRoomCreateForm is { } form) form.Name = string.Empty;
        IsTemporaryRoomFormOpen = false;
        await chat.RefreshTemporaryRoomAsync(created.Channel.Id).ConfigureAwait(true);
        return (true, string.Empty);
    }

    [RelayCommand]
    private void OpenTemporaryRoomChat(ChannelSummary? channel)
    {
        if (channel?.IsTemporary != true) return;
        SelectedVoiceRoom = null;
        Chat?.SelectChannel(channel.Id);
    }
}

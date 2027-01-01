using Rokat.Client.Application.DirectMessages;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Routes server and direct-message profile requests to the shared popup.</summary>
public sealed partial class MainWindowViewModel
{
    internal ProfileCardSession CardSession { get; }
    public Profile.ProfileCardViewModel ProfileCard => CardSession.Card;
    public bool IsProfileCardOpen => CardSession.IsOpen;

    public Task<bool> OpenProfileCardAsync(Guid userId) =>
        CardSession.OpenAsync(ActiveContext, userId, PresenceSelector);

    internal Task<bool> OpenDirectProfileCardAsync(DirectConversationKey key)
    {
        if (key.PeerId == key.ProfileId || DirectMessages?.IsViewingConversation(key) != true)
            return Task.FromResult(false);
        var context = Contexts.FirstOrDefault(entry => entry is { IsConnected: true, SetupRequired: false } &&
            entry.InstanceId == key.InstanceId && entry.UserId == key.ProfileId);
        return CardSession.OpenAsync(context, key.PeerId, PresenceSelector, key, DirectMessages);
    }

    public void CloseProfileCard() => CardSession.Close();

    private void EditProfileFromCard()
    {
        SettingsTab = "profile";
        IsSettingsOpen = true;
    }
}

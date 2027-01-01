using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Applies snapshot permissions to the management target without changing the readable conversation.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ManagementSelectedChannelItem))]
    private partial Models.Chat.ChatChannelItem? ManagementSelection { get; set; }

    private bool _suppressManagementSelectionActions;
    private bool _canManageChannels;

    public bool CanManageChannels => !_lifetimeToken.IsCancellationRequested && _canManageChannels;

    public Models.Chat.ChatChannelItem? ManagementSelectedChannelItem
    {
        get => ManagementSelection;
        set
        {
            if (_lifetime.IsCancellationRequested) return;
            if (value is not null && !Channels.Contains(value)) return;
            ManagementSelection = value;
        }
    }

    private Guid? BeginManagementSelectionRefresh()
    {
        _suppressManagementSelectionActions = true;
        return ManagementSelectedChannelItem?.Summary.Id;
    }

    private void EndManagementSelectionRefresh(Guid? previousId)
    {
        try
        {
            ManagementSelectedChannelItem = Channels.FirstOrDefault(item => item.Summary.Id == previousId)
                                            ?? SelectedChannelItem ?? Channels.FirstOrDefault();
        }
        finally
        {
            _suppressManagementSelectionActions = false;
        }

        RefreshManagementSelection();
    }

    private void InvalidateManagementPermissions()
    {
        if (_lifetime.IsCancellationRequested) return;
        SetProperty(ref _canManageChannels, false, nameof(CanManageChannels));
    }

    private void RefreshManagementSelection()
    {
        if (_lifetime.IsCancellationRequested) return;
        var selected = ManagementSelectedChannelItem?.Summary;
        var permissions = selected is null
            ? _coordinator.ServerPermissions
            : _coordinator.GetChannelPermissions(selected.Id);
        SetProperty(ref _canManageChannels, permissions.HasFlag(ChannelPermission.ManageChannels),
            nameof(CanManageChannels));
    }
}

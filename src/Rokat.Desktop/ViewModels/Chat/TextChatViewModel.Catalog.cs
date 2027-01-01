using System.ComponentModel;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Opens the catalog in the current server session and retains its transfer queue across panel visits.</summary>
public sealed partial class TextChatViewModel
{
    public Files.FileCatalogViewModel? Catalog { get; private set; }

    public bool CanOpenCatalog => !_lifetimeToken.IsCancellationRequested &&
                                  _coordinator.ServerPermissions.HasFlag(ChannelPermission.UseFileStorage);

    public bool IsCatalogOpen => Catalog?.IsOpen == true;

    public ChannelPermission? EveryoneServerPermissions => _coordinator.EveryoneServerPermissions;

    internal ChannelPermission? GetEveryoneChannelPermissions(Guid channelId) =>
        _coordinator.GetEveryoneChannelPermissions(channelId);

    internal bool IsChannelPermissionElevated(Guid channelId, ChannelPermission permission) =>
        GetEveryoneChannelPermissions(channelId)?.HasFlag(permission | ChannelPermission.ViewChannel) != true;

    internal bool IsServerPermissionElevated(ChannelPermission permission) =>
        EveryoneServerPermissions?.HasFlag(permission) != true;

    internal Task OpenCatalogAsync(bool cardsView)
    {
        if (!CanOpenCatalog) return Task.CompletedTask;
        var catalog = Catalog ??= CreateCatalog(cardsView);
        return catalog.OpenCommand.CanExecute(null) ? catalog.OpenCommand.ExecuteAsync(null) : Task.CompletedTask;
    }

    private Files.FileCatalogViewModel CreateCatalog(bool cardsView)
    {
        var catalog = new Files.FileCatalogViewModel(SessionContext, _apis.Files, _lifetimeToken);
        catalog.UpdateAccessToken(_featureAccessToken);
        catalog.SetPermissions(_coordinator.ServerPermissions, EveryoneServerPermissions);
        catalog.IsCardsView = cardsView;
        catalog.PropertyChanged += OnCatalogChanged;
        if (_notificationService is DesktopNotificationService notifications)
            notifications.TrackCatalog(catalog, ContextKey, ServerName);
        return catalog;
    }

    private void RefreshCatalogPermissions()
    {
        Catalog?.SetPermissions(_coordinator.ServerPermissions, EveryoneServerPermissions);
        OnPropertyChanged(nameof(CanOpenCatalog));
    }

    private void OnCatalogChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Files.FileCatalogViewModel.IsOpen):
                OnPropertyChanged(nameof(IsCatalogOpen));
                break;
            case nameof(Files.FileCatalogViewModel.IsCardsView):
                OnPropertyChanged(nameof(Catalog));
                break;
        }
    }
}

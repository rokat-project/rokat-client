using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Models.Video;

/// <summary>Projects a saved server, owns its bounded artwork and tracks unread state without owning its connection.</summary>
public sealed partial class ServerNavigationItem : ObservableObject, IDisposable
{
    private Uri _serverAddress;
    private bool _wasConnected;

    public ServerNavigationItem(ServerContextEntry entry,
        Func<Uri, CancellationToken, Task<ServerInfoResponse>> readInfo)
    {
        Entry = entry;
        _serverAddress = entry.ServerAddress;
        _wasConnected = entry.IsConnected;
        Artwork = new ViewModels.Servers.ServerDetailsViewModel(readInfo);
        entry.PropertyChanged += OnEntryChanged;
        _ = Artwork.LoadAsync(entry.ServerAddress);
    }

    public ServerContextEntry Entry { get; }
    public ViewModels.Servers.ServerDetailsViewModel Artwork { get; }
    public TextValue Name => Entry.SetupRequired ? SetupRequiredText : TextValue.Raw(Entry.ServerName);
    public bool SetupRequired => Entry.SetupRequired;
    public TextValue SetupRequiredText => TextValue.Resource("ServerSetupRequired");

    public string Initials => ServerTabInitials.FromName(Entry.ServerName);

    public bool ShowTabText => SetupRequired;
    public TextValue TabText => Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    public partial long UnreadCount { get; internal set; }

    public bool HasUnread => !SetupRequired && UnreadCount > 0;

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs args)
    {
        var address = Entry.ServerAddress;
        if (_serverAddress != address || (!_wasConnected && Entry.IsConnected))
        {
            _serverAddress = address;
            _ = Artwork.LoadAsync(address);
        }

        _wasConnected = Entry.IsConnected;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(SetupRequired));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(SetupRequiredText));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(ShowTabText));
        OnPropertyChanged(nameof(TabText));
    }

    public void Dispose()
    {
        Entry.PropertyChanged -= OnEntryChanged;
        Artwork.Dispose();
    }
}

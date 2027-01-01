using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Models.Video;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Opens a personal screen stream in the shared Rokat viewer.</summary>
public sealed partial class VideoViewModel
{
    private bool _notifiedCallScreen;

    public bool HasCallScreen => GetCallScreen() is not null;

    public bool IsViewingCallScreen => _viewing?.Stream is { } stream && IsRemoteCallScreen(stream);

    private void NotifyCallScreenAvailability()
    {
        var available = HasCallScreen;
        if (_notifiedCallScreen == available) return;
        _notifiedCallScreen = available;
        OnPropertyChanged(nameof(HasCallScreen));
    }

    [RelayCommand]
    private Task WatchCallScreenAsync()
    {
        var screen = GetCallScreen();
        if (screen is null || !CanExecuteOpenStream(screen) || ReferenceEquals(SelectedStream, screen))
            return Task.CompletedTask;
        return RunAsync(() => OpenViewerAsync(screen, StreamViewerPlacement.Minimized));
    }

    private RemoteStreamTileViewModel? GetCallScreen() => IsDirectPlayback
        ? RemoteStreams.FirstOrDefault(IsRemoteScreen) : null;

    private bool IsDirectPlayback => _media?.PlaybackSession?.ChannelId == Guid.Empty;

    private bool IsRemoteCallScreen(RemoteStreamTileViewModel stream) => IsDirectPlayback && IsRemoteScreen(stream);

    private static bool IsRemoteScreen(RemoteStreamTileViewModel stream) =>
        stream is { IsLocal: false, Source: MediaTrackSource.Screen };
}

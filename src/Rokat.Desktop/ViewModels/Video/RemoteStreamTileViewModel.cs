using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Media;
using Rokat.Media.Capture;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Owns a remote snapshot or borrows the active local capture surface for one exact publication.</summary>
public sealed partial class RemoteStreamTileViewModel(
    string trackId,
    string identity,
    MediaTrackSource source,
    TextValue displayName,
    bool isLocal = false) : ObservableObject, IDisposable
{
    private Bitmap? _borrowedPreviewImage;
    private CaptureSource? _sharedWindow;

    [ObservableProperty] public partial bool IsSelected { get; set; }
    public bool IsScreen => Source == MediaTrackSource.Screen;
    public bool IsCamera => Source == MediaTrackSource.Camera;

    public bool IsLocal { get; } = isLocal;
    public string TrackId { get; } = trackId;
    public string Identity { get; } = identity;
    public MediaTrackSource Source { get; } = source;
    [ObservableProperty] public partial TextValue DisplayName { get; set; } = displayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceRoomPreviewImage))]
    public partial Bitmap? Image { get; set; }

    public Bitmap? VoiceRoomPreviewImage => _borrowedPreviewImage ?? Image;

    internal void SetBorrowedPreviewImage(Bitmap? image)
    {
        if (ReferenceEquals(_borrowedPreviewImage, image)) return;
        _borrowedPreviewImage = image;
        OnPropertyChanged(nameof(VoiceRoomPreviewImage));
    }

    [ObservableProperty]
    public partial TextValue SourceLabel { get; private set; } =
        TextValue.Resource(source == MediaTrackSource.Camera ? "UiCamera" : isLocal ? "VideoDisplay" : "VideoScreen");

    internal void UpdateLocalScreenSource(string? sourceId, CaptureSource? publishedScreen)
    {
        if (!IsLocal || !IsScreen) return;
        if (sourceId?.StartsWith("window:", StringComparison.Ordinal) != true)
        {
            _sharedWindow = null;
            SourceLabel = TextValue.Resource("VideoDisplay");
            return;
        }

        var window = publishedScreen?.Id == sourceId ? publishedScreen : null;
        if (window is not null && window == _sharedWindow) return;
        _sharedWindow = window;
        var title = window?.DisplayName.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(title))
        {
            SourceLabel = TextValue.Resource("VideoWindow");
            return;
        }

        const int maxLength = 15;
        var text = new StringInfo(title);
        SourceLabel = TextValue.Raw(text.LengthInTextElements <= maxLength
            ? title
            : text.SubstringByTextElements(0, maxLength - 1) + "…");
    }

    public void SetSnapshot(Bitmap image)
    {
        var previous = Image;
        Image = image;
        previous?.Dispose();
    }

    public void Dispose()
    {
        SetBorrowedPreviewImage(null);
        var previous = Image;
        Image = null;
        if (!IsLocal) previous?.Dispose();
    }
}

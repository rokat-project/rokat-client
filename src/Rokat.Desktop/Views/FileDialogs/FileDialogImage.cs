using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Controls.Loading;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Displays a cancellable local image thumbnail or preview.</summary>
public sealed class FileDialogImage : Image
{
    public static readonly StyledProperty<string?> SourcePathProperty =
        AvaloniaProperty.Register<FileDialogImage, string?>(nameof(SourcePath));
    public static readonly StyledProperty<bool> IsPreviewProperty =
        AvaloniaProperty.Register<FileDialogImage, bool>(nameof(IsPreview));
    public static readonly DirectProperty<FileDialogImage, bool> HasImageProperty =
        AvaloniaProperty.RegisterDirect<FileDialogImage, bool>(nameof(HasImage), x => x.HasImage);

    private CancellationTokenSource? _load;
    private FileDialogImageCache.Lease? _lease;
    private bool _attached;
    private bool _hasImage;

    public FileDialogImage() => LoadingState.SetKind(this, LoadingSkeletonKind.Image);

    public string? SourcePath { get => GetValue(SourcePathProperty); set => SetValue(SourcePathProperty, value); }
    public bool IsPreview { get => GetValue(IsPreviewProperty); set => SetValue(IsPreviewProperty, value); }
    public bool HasImage { get => _hasImage; private set => SetAndRaise(HasImageProperty, ref _hasImage, value); }

    public static bool IsSupported(string path) => FileDialogImageCache.IsSupported(path);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Reload();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_attached && (change.Property == SourcePathProperty || change.Property == IsPreviewProperty))
            Reload();
    }

    private void Clear()
    {
        _load?.Cancel();
        _load = null;
        LoadingState.SetIsLoading(this, false);
        Source = null;
        HasImage = false;
        _lease?.Dispose();
        _lease = null;
    }

    private void Reload()
    {
        Clear();
        if (SourcePath is not { } path || !IsSupported(path)) return;
        var load = new CancellationTokenSource();
        _load = load;
        LoadingState.SetIsLoading(this, true);
        _ = LoadAsync(path, IsPreview, load);
    }

    private async Task LoadAsync(string path, bool preview, CancellationTokenSource load)
    {
        try
        {
            var lease = await FileDialogImageCache.AcquireAsync(path, preview, load.Token);
            if (!_attached || _load != load || load.IsCancellationRequested)
            {
                lease?.Dispose();
                return;
            }
            _lease = lease;
            Source = lease?.Bitmap;
            HasImage = Source is not null;
        }
        finally
        {
            if (_load == load)
            {
                _load = null;
                LoadingState.SetIsLoading(this, false);
            }
            load.Dispose();
        }
    }
}

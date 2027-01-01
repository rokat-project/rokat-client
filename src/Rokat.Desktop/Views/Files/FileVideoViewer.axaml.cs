using Avalonia.Controls;
using Avalonia.Interactivity;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Views.Files;

/// <summary>Hosts the shared file player in a catalog overlay with original-file downloads and scoped cancellation.</summary>
public sealed partial class FileVideoViewer : UserControl
{
    private readonly CancellationTokenSource _lifetime = new();
    private Func<CancellationToken, Task>? _download;
    private IDisposable? _backgroundScope;
    private bool _closed;
    public event EventHandler? Closed;

    public FileVideoViewer()
    {
        InitializeComponent();
        Player.DownloadRequested += OnDownloadClick;
        SizeChanged += (_, _) => DownloadLabel.IsVisible = Bounds.Width >= 560;
        DetachedFromVisualTree += (_, _) => Close();
    }

    public void Open(string name, Func<CancellationToken, Task<Stream>> open,
        Func<AttachmentPreviewSize, CancellationToken, Task<ImagePreview.Lease>>? readPoster,
        Func<CancellationToken, Task> download,
        ViewModels.Files.FileDownloadsViewModel downloads,
        bool audio = false, Func<CancellationToken, Task<AudioPreview>>? readAudio = null)
    {
        if (_closed) return;
        _backgroundScope ??= ModalBackground.CoverWindow(this);
        NameText.Text = Player.FileName = name;
        Player.IsAudio = audio;
        MediaIcon.Kind = audio ? LucideIconKind.AudioLines : LucideIconKind.Video;
        Player.VerticalAlignment =
            audio ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Stretch;
        Player.MaxWidth = audio ? Controls.Files.FileVideoPlayerView.CompactAudioWidth : double.PositiveInfinity;
        ToolTip.SetTip(NameText, name);
        DownloadsArea.DataContext = DownloadNoticesHost.DataContext = downloads;
        _download = download;
        Player.OpenSource = open;
        Player.ReadPoster = readPoster;
        Player.ReadAudio = readAudio;
        _ = Player.StartPlaybackAsync();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        _backgroundScope?.Dispose();
        _backgroundScope = null;
        Player.StopPlayback();
        _download = null;
        _lifetime.Dispose();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs args)
    {
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void OnDownloadClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(DownloadFileAsync());

    private async Task DownloadFileAsync()
    {
        if (_download is not { } download || _closed) return;
        DownloadButton.IsEnabled = false;
        DownloadIcon.Kind = LucideIconKind.LoaderCircle;
        ErrorNotice.IsActive = false;
        try
        {
            await download(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_closed)
            {
                ErrorNotice.EventKey = new object();
                ErrorNotice.IsActive = true;
            }
        }
        finally
        {
            if (!_closed)
            {
                DownloadButton.IsEnabled = true;
                DownloadIcon.Kind = LucideIconKind.Download;
            }
        }
    }
}

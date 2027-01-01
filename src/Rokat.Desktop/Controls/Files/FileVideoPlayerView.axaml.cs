using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.LibVLC;
using Rokat.Media.Playback;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Displays callback-decoded video and compact audio controls.</summary>
public sealed partial class FileVideoPlayerView : UserControl, IFilePlaybackSession
{
    internal const double InlineControlsHeight = 52;

    public static readonly StyledProperty<Func<CancellationToken, Task<Stream>>?> OpenSourceProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, Func<CancellationToken, Task<Stream>>?>(nameof(OpenSource));

    public static readonly StyledProperty<Func<AttachmentPreviewSize, CancellationToken, Task<ImagePreview.Lease>>?>
        ReadPosterProperty =
            AvaloniaProperty
                .Register<FileVideoPlayerView, Func<AttachmentPreviewSize, CancellationToken, Task<ImagePreview.Lease>>
                    ?>(
                    nameof(ReadPoster));

    public static readonly StyledProperty<Func<CancellationToken, Task<AudioPreview>>?> ReadAudioProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, Func<CancellationToken, Task<AudioPreview>>?>(nameof(ReadAudio));

    public static readonly StyledProperty<bool> IsAccessAllowedProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, bool>(nameof(IsAccessAllowed), true);

    public static readonly StyledProperty<string> FileNameProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, string>(nameof(FileName), string.Empty);

    public static readonly StyledProperty<long> FileSizeProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, long>(nameof(FileSize));

    public static readonly StyledProperty<long> DurationMillisecondsProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, long>(nameof(DurationMilliseconds));

    public static readonly StyledProperty<bool> IsAudioProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, bool>(nameof(IsAudio));

    public static readonly StyledProperty<bool> IsVoiceMessageProperty =
        AvaloniaProperty.Register<FileVideoPlayerView, bool>(nameof(IsVoiceMessage));

    private static int _preferredVolume = 70, _lastAudibleVolume = 70;
    private static readonly TimeSpan ActiveFrameInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan PausedFrameInterval = TimeSpan.FromMilliseconds(200);
    private readonly DispatcherTimer _timer = new() { Interval = ActiveFrameInterval };
    private readonly DispatcherTimer _seekTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _controlsTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private LibVlcFileVideoPlayer? _player;
    private CancellationTokenSource? _request;
    private Task _release = Task.CompletedTask;
    private WriteableBitmap? _bitmap;
    private FileVideoFrame _displayed = FileVideoFrame.Empty;
    private Window? _fullscreen;
    private readonly bool _initialized;
    private readonly AudioPreviewLoader _audioLoader;
    private AudioPreview? _audioPreview;
    private bool _updating, _starting, _failed, _seeking, _scrubbing, _pauseRequested;
    private bool? _pausedIntent;
    private long? _pendingSeek;
    private long _seekDeadline, _seekRevision, _controlsHideAt;
    private float _playbackRate = 1;
    private ControlPresentation? _controlPresentation;
    private TimePresentation? _timePresentation;

    private readonly record struct ControlPresentation(
        bool Audio,
        bool Voice,
        bool Available,
        bool HasPlayer,
        bool Loading,
        bool Playing,
        bool Ended,
        bool CanSeek,
        bool HasDuration,
        bool Buffering,
        bool HasFrame,
        bool Failed,
        bool Starting,
        bool Seeking,
        bool Fullscreen,
        bool Wide,
        int Volume,
        float Rate,
        string Name);

    private readonly record struct TimePresentation(
        long Seconds,
        long LengthSeconds,
        bool HasDuration,
        bool Audio,
        string? Title,
        long Size,
        bool Seeking,
        long PreviewSeconds);

    public Func<CancellationToken, Task<Stream>>? OpenSource
    {
        get => GetValue(OpenSourceProperty);
        set => SetValue(OpenSourceProperty, value);
    }

    public Func<AttachmentPreviewSize, CancellationToken, Task<ImagePreview.Lease>>? ReadPoster
    {
        get => GetValue(ReadPosterProperty);
        set => SetValue(ReadPosterProperty, value);
    }

    public Func<CancellationToken, Task<AudioPreview>>? ReadAudio
    {
        get => GetValue(ReadAudioProperty);
        set => SetValue(ReadAudioProperty, value);
    }

    public bool IsAccessAllowed
    {
        get => GetValue(IsAccessAllowedProperty);
        set => SetValue(IsAccessAllowedProperty, value);
    }

    public string FileName
    {
        get => GetValue(FileNameProperty);
        set => SetValue(FileNameProperty, value);
    }

    public long FileSize
    {
        get => GetValue(FileSizeProperty);
        set => SetValue(FileSizeProperty, value);
    }

    public long DurationMilliseconds
    {
        get => GetValue(DurationMillisecondsProperty);
        set => SetValue(DurationMillisecondsProperty, value);
    }

    public bool IsAudio
    {
        get => GetValue(IsAudioProperty);
        set => SetValue(IsAudioProperty, value);
    }

    public bool IsVoiceMessage
    {
        get => GetValue(IsVoiceMessageProperty);
        set => SetValue(IsVoiceMessageProperty, value);
    }

    public bool IsFullscreen => _fullscreen is not null;

    private bool IsLoading => _starting || (_player is { State.Ended: false } &&
                                            (IsAudio ? _player.State.IsBuffering : _displayed.Width == 0));

    private bool IsPlaying => _player is { State.Ended: false } player &&
                              (_pausedIntent is { } paused ? !paused : player.State.IsPlaying);

    public FileVideoPlayerView()
    {
        InitializeComponent();
        _audioLoader = new AudioPreviewLoader(ShowAudioPreview);
        VolumeSlider.Value = _preferredVolume;
        _initialized = true;
        _timer.Tick += (_, _) => UpdateFrame();
        InitializeInteractions();
        VideoCanvas.AttachedToVisualTree += (_, _) =>
        {
            _posterViewport = new AttachmentPreviewViewport(VideoCanvas, TryLoadPoster);
            TryLoadPoster();
        };
        VideoCanvas.DetachedFromVisualTree += (_, _) =>
        {
            _posterViewport?.Dispose();
            _posterViewport = null;
            CancelPoster(false);
        };
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            Strings.CultureMessenger.Register<FileVideoPlayerView, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.OnCultureChanged());
            ClientCache.Shared.Clearing += OnPosterCacheClearing;
            ClientCache.Shared.Cleared += OnPosterCacheCleared;
            DesktopAudioPreferences.OutputChanged += OnAudioOutputChanged;
            UpdateLabels();
            TryLoadPoster();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            _inViewport = false;
            UpdateAudioPreview();
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            ClientCache.Shared.Clearing -= OnPosterCacheClearing;
            ClientCache.Shared.Cleared -= OnPosterCacheCleared;
            DesktopAudioPreferences.OutputChanged -= OnAudioOutputChanged;
            StopPlayback();
            CancelPoster(true);
        };
        EffectiveViewportChanged += (_, args) =>
        {
            _inViewport = args.EffectiveViewport.Intersects(new Rect(Bounds.Size));
            UpdateAudioPreview();
            if (_inViewport) TryLoadPoster();
            else if (_fullscreen is null) StopPlayback();
        };
        UpdateLabels();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_initialized) return;
        if (change.Property == IsAudioProperty || change.Property == IsVoiceMessageProperty)
        {
            CancelPoster(true);
            UpdateLabels();
        }
        if (change.Property == OpenSourceProperty) _audioLoader.Update(null);
        if (change.Property == IsAudioProperty || change.Property == IsVoiceMessageProperty ||
            change.Property == OpenSourceProperty || change.Property == ReadAudioProperty ||
            change.Property == IsAccessAllowedProperty || change.Property == IsVisibleProperty)
            UpdateAudioPreview();

        if (change.Property == OpenSourceProperty || (change.Property == IsAccessAllowedProperty && !IsAccessAllowed))
        {
            CancelPoster(true);
            _failed = false;
            StopPlayback();
        }

        if (change.Property == ReadPosterProperty) CancelPoster(true);
        if (change.Property == OpenSourceProperty || change.Property == IsAccessAllowedProperty ||
            change.Property == ReadPosterProperty) TryLoadPoster();
        if (change.Property == IsAccessAllowedProperty || change.Property == OpenSourceProperty ||
            change.Property == FileNameProperty || change.Property == FileSizeProperty ||
            change.Property == DurationMillisecondsProperty) UpdateLabels();
    }

    public async Task StartPlaybackAsync()
    {
        if (_starting || !IsAccessAllowed || OpenSource is not { } open) return;
        CancelPoster(false);
        var posterWork = _posterWork;
        ResetPlayback(false);
        var request = _request = new CancellationTokenSource();
        var token = request.Token;
        _starting = true;
        _failed = false;
        VolumeSlider.Value = _preferredVolume;
        var previousRelease = FilePlaybackCoordinator.Activate(this);
        UpdateLabels();
        try
        {
            await previousRelease;
            await posterWork;
            await _release;
            token.ThrowIfCancellationRequested();
            var source = await open(token);
            if (token.IsCancellationRequested)
            {
                await source.DisposeAsync();
                token.ThrowIfCancellationRequested();
            }

            var player = _player = new LibVlcFileVideoPlayer();
            await player.SetOutputDeviceAsync(DesktopAudioPreferences.Load().OutputId);
            await player.SetPlaybackRateAsync(IsVoiceMessage ? _playbackRate : 1);
            await player.StartAsync(source, (int)VolumeSlider.Value, token);
            if (!ReferenceEquals(_request, request)) return;
            await player.SetVolumeAsync((int)VolumeSlider.Value);
            if (token.IsCancellationRequested || !ReferenceEquals(_request, request) ||
                !ReferenceEquals(_player, player)) return;
            _timer.Start();
            ShowControls();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (ReferenceEquals(_request, request))
            {
                ResetPlayback(false);
                _failed = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _starting = false;
            UpdateLabels();
        }
    }

    public void StopPlayback()
    {
        CancelPoster(false);
        ResetPlayback(true);
    }

    Task IFilePlaybackSession.StopAndGetRelease()
    {
        StopPlayback();
        return _release;
    }

    private void ResetPlayback(bool closeFullscreen)
    {
        _timer.Stop();
        SetFrameInterval(ActiveFrameInterval);
        _seekTimer.Stop();
        _seeking = false;
        _scrubbing = false;
        _starting = false;
        _pendingSeek = null;
        _seekDeadline = 0;
        _pausedIntent = null;
        _pauseRequested = false;
        ++_seekRevision;
        var request = _request;
        _request = null;
        request?.Cancel();
        var player = _player;
        _player = null;
        if (player is not null) _release = ReleaseAsync(_release, player, request);
        else request?.Dispose();
        if (closeFullscreen) _fullscreen?.Close();
        VideoImage.Source = PosterBitmap;
        _bitmap?.Dispose();
        _bitmap = null;
        _displayed = FileVideoFrame.Empty;
        _updating = true;
        SeekSlider.Value = 0;
        _updating = false;
        ShowControls();
        UpdateLabels();
    }

    private static async Task ReleaseAsync(Task previous, LibVlcFileVideoPlayer player, CancellationTokenSource? request)
    {
        try
        {
            await previous;
            await player.DisposeAsync();
        }
        catch (Exception)
        {
            /* Native teardown must not escape an asynchronous visual detach. */
        }
        finally
        {
            request?.Dispose();
        }
    }

    private void UpdateFrame()
    {
        if (_player is not { } player)
        {
            _timer.Stop();
            return;
        }
        var state = player.State;
        if (state.Failed)
        {
            ResetPlayback(false);
            _failed = true;
            UpdateLabels();
            return;
        }

        if (_pausedIntent is { } paused && state.IsPlaying == !paused) _pausedIntent = null;
        // Audio playback needs the native state/timeline, but never a decoded video frame.
        var frame = IsAudio ? FileVideoFrame.Empty : player.Frame;
        if (frame.Width > 0 && frame != _displayed)
        {
            if (_bitmap is null || _bitmap.PixelSize != new PixelSize(frame.Width, frame.Height))
            {
                VideoImage.Source = null;
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96),
                    PixelFormats.Bgra8888,
                    AlphaFormat.Opaque);
            }

            using var target = _bitmap.Lock();
            if (player.CopyFrame(frame, target.Address, target.RowBytes))
            {
                _displayed = frame;
                VideoImage.Source = _bitmap;
                VideoImage.InvalidateVisual();
            }
        }

        if (!_scrubbing && !_seekTimer.IsEnabled && _pendingSeek is { } targetTime &&
            (Math.Abs(state.Time - targetTime) < 750 || Environment.TickCount64 >= _seekDeadline))
        {
            _pendingSeek = null;
            _seeking = false;
        }

        _updating = true;
        try
        {
            var maximum = Math.Max(1, state.Length);
            if (double.IsNaN(SeekSlider.Maximum) || !SeekSlider.Maximum.Equals(maximum))
            {
                SeekSlider.Maximum = maximum;
                SeekSlider.SmallChange = Math.Min(5000, maximum);
                SeekSlider.LargeChange = Math.Min(10000, maximum);
            }

            if (!_seeking)
            {
                var position = Math.Min(state.Ended ? state.Length : state.Time, maximum);
                if (double.IsNaN(SeekSlider.Value) || !SeekSlider.Value.Equals(position)) SeekSlider.Value = position;
            }
        }
        finally
        {
            _updating = false;
        }

        UpdateLabels();
        if (state.Ended && !_seeking && !_scrubbing && !_seekTimer.IsEnabled) _timer.Stop();
        // VLC may publish the requested timestamp before the seek frame is available.
        // Keep the fast timer through the existing seek deadline even if the slider has already settled.
        var stablePause = _pauseRequested && state is { IsPlaying: false, IsBuffering: false, Ended: false } &&
                          !_starting && _pausedIntent is null && !_scrubbing && !_seeking &&
                          !_seekTimer.IsEnabled && Environment.TickCount64 >= _seekDeadline;
        SetFrameInterval(stablePause ? PausedFrameInterval : ActiveFrameInterval);
    }

    private void SetFrameInterval(TimeSpan interval)
    {
        if (_timer.Interval != interval) _timer.Interval = interval;
    }

    private void OnCultureChanged()
    {
        UpdateLabels(true);
    }

    private void UpdateLabels(bool force = false)
    {
        if (!_initialized) return;
        var state = _player?.State ?? FileVideoState.Empty;
        var loading = IsLoading;
        var available = IsAccessAllowed && OpenSource is not null;
        var title = !available ? IsAudio ? "FileAudioNoAccess" : "FileVideoNoAccess" :
            _failed ? "FileVideoFailedTitle" :
            loading ? IsAudio ? "FileAudioLoading" : "VideoLoading" : null;
        UpdateTimeLabels(state, title, force);
        var presentation = new ControlPresentation(IsAudio, IsVoiceMessage, available, _player is not null,
            loading, IsPlaying, state.Ended, state.CanSeek, state.Length > 0, state.IsBuffering, _displayed.Width > 0,
            _failed, _starting, _seeking, _fullscreen is not null, PlayerSurface.Bounds.Width >= 320,
            (int)VolumeSlider.Value, _playbackRate, FileName);
        // Native snapshots also advance while paused (seek/buffering/end). Keep observing them,
        // but only state changes can reconfigure controls and layout.
        if (!force && _controlPresentation == presentation) return;
        _controlPresentation = presentation;
        ApplyMediaLayout();
        VideoImage.IsVisible = !IsAudio;
        var playKey = IsAudio && loading ? "Cancel" :
            IsAudio && _failed ? "UiRetry" :
            state.Ended ? "UiReplay" :
            IsPlaying ? "UiPause" : "UiPlay";
        PlayIcon.Kind = IsAudio && loading ? LucideIconKind.X : IsPlaying ? LucideIconKind.Pause : LucideIconKind.Play;
        PlayButton.IsEnabled = available && (IsAudio || !loading);
        SetActionLabel(PlayButton, playKey);
        StopButton.IsEnabled = _player is not null || _starting;
        FullscreenButton.IsEnabled = available || _fullscreen is not null;
        FullscreenIcon.Kind = _fullscreen is null ? LucideIconKind.Maximize : LucideIconKind.Minimize;
        PlayerSurface.RowDefinitions[1].Height =
            new GridLength(!IsAudio && _fullscreen is null ? InlineControlsHeight : 0);
        Grid.SetRow(TransportPanel, !IsAudio && _fullscreen is null ? 1 : 0);
        TransportPanel.Height = _fullscreen is null || IsAudio
            ? double.NaN
            : InlineControlsHeight - TransportPanel.Margin.Top - TransportPanel.Margin.Bottom;
        TransportPanel.VerticalAlignment = IsAudio ? VerticalAlignment.Center :
            _fullscreen is null ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        SetActionLabel(FullscreenButton, _fullscreen is null ? "UiFullScreen" : "UiExitFullScreen");
        SeekSlider.IsEnabled = state is { CanSeek: true, Length: > 0, Ended: false };
        var muted = VolumeSlider.Value < 1;
        VolumeIcon.Kind = muted ? LucideIconKind.VolumeX :
            VolumeSlider.Value < 50 ? LucideIconKind.Volume1 : LucideIconKind.Volume2;
        SetActionLabel(MuteButton, muted ? "UiEnableSound" : "FileVideoMute");
        VolumeSlider.Width = IsAudio ? 52 : PlayerSurface.Bounds.Width >= 320 ? 56 : 40;
        var volumeLabel = Strings.Get(IsAudio ? "FileAudioVolume" : "VideoVolume");
        ToolTip.SetTip(VolumeSlider, $"{volumeLabel} · {(int)VolumeSlider.Value}%");
        StatusPanel.IsVisible = !IsAudio && (_displayed.Width == 0 || state.Ended);
        StatusMessage.IsVisible = !available || _failed || loading;
        StatusText.Text = title is null ? string.Empty : Strings.Get(title);
        StartButton.IsEnabled = available;
        StartButton.IsVisible = available;
        var startKey = loading ? "Cancel" : _failed ? "UiRetry" : state.Ended ? "UiReplay" : "UiPlay";
        StartIcon.Kind = loading ? LucideIconKind.X : LucideIconKind.Play;
        SetActionLabel(StartButton, startKey);
        PlaybackBadge.IsVisible = !IsAudio && _displayed.Width > 0 && !state.Ended && (!IsPlaying || state.IsBuffering);
        BadgeText.Text = Strings.Get(state.IsBuffering ? "FileVideoBuffering" : "UiPaused");
        SeekPreview.IsVisible = _seeking && !IsAudio;
        UpdateAudioName();
        AudioDownloadButton.IsEnabled = available;
        PlaybackRateButton.IsEnabled = available;
        PlaybackRateButton.Content = _playbackRate switch
        {
            1.5f => "1.5×",
            2f => "2×",
            _ => "1×"
        };
        var rateLabel = $"{Strings.Get("VoiceMessagePlaybackRate")} · {PlaybackRateButton.Content}";
        ToolTip.SetTip(PlaybackRateButton, rateLabel);
        _fullscreen?.Title = FileName;
        if (!IsPlaying || loading || _seeking) ShowControls();
    }

    private void UpdateTimeLabels(FileVideoState state, string? title, bool force)
    {
        var length = state.Length > 0 ? state.Length : Math.Max(0, DurationMilliseconds);
        var time = state.Ended ? state.Length : _seeking ? (long)SeekSlider.Value : state.Time;
        var presentation = new TimePresentation(Math.Max(0, time) / 1000, length / 1000,
            length > 0, IsAudio, title, FileSize, _seeking,
            _seeking ? Math.Max(0, (long)SeekSlider.Value) / 1000 : 0);
        if (!force && _timePresentation == presentation) return;
        _timePresentation = presentation;
        if (_seeking) SeekPreviewText.Text = FormatTime((long)SeekSlider.Value);
        var text = IsAudio && title is not null
            ? Strings.Get(title)
            : length > 0
                ? $"{FormatTime(time)} / {FormatTime(length)}"
                : IsAudio
                    ? "0:00 / —:—"
                    : "—:—";
        var details = IsAudio && title is null && FileSize > 0
            ? $"{text} · {AttachmentImageInfo.FormatSize(FileSize)}" : text;
        TimeText.Text = IsVoiceMessage ? details : text;
        ToolTip.SetTip(TimeText, details);
    }

    private static void SetActionLabel(Control control, string key)
    {
        var label = Strings.Get(key);
        ToolTip.SetTip(control, label);
    }

    private static string FormatTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }

    private void OnPlaybackRateClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(CyclePlaybackRateAsync());

    private async Task CyclePlaybackRateAsync()
    {
        if (!IsVoiceMessage || !IsAccessAllowed) return;
        _playbackRate = _playbackRate switch
        {
            1f => 1.5f,
            1.5f => 2f,
            _ => 1f
        };
        UpdateLabels();
        if (_player is { } player) await RunCommandAsync(() => player.SetPlaybackRateAsync(_playbackRate));
    }

    private void OnAudioOutputChanged(string outputId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached && _player is { } player) _ = RunCommandAsync(() => player.SetOutputDeviceAsync(outputId));
        });
    }

    private async Task RunCommandAsync(Func<Task> command)
    {
        var player = _player;
        try
        {
            await command();
        }
        catch (Exception)
        {
            if (ReferenceEquals(player, _player))
            {
                ResetPlayback(false);
                _failed = true;
                UpdateLabels();
            }
        }
    }
}

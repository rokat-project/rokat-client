using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Keeps pointer-based timeline dragging, volume and fullscreen interaction scoped to the current file player.</summary>
public sealed partial class FileVideoPlayerView
{
    private Control? _fullscreenReturnFocus;

    private void InitializeInteractions()
    {
        _seekTimer.Tick += (_, _) => UiEvent.Observe(CommitSeekAsync());
        _controlsTimer.Tick += (_, _) => HideIdleControls();
        PlayerSurface.SizeChanged += (_, _) => UpdateLabels();
        PlayerSurface.PointerMoved += (_, _) => ShowControls();
        PlayerSurface.AddHandler(GotFocusEvent, (_, _) => ShowControls(), RoutingStrategies.Bubble);
        SeekSlider.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!SeekSlider.IsEnabled || !args.GetCurrentPoint(SeekSlider).Properties.IsLeftButtonPressed) return;
            _scrubbing = true;
            _seeking = true;
            _seekTimer.Stop();
            ShowControls();
            SetFrameInterval(ActiveFrameInterval);
        }, RoutingStrategies.Tunnel, true);
        SeekSlider.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (_scrubbing) UiEvent.Observe(CommitSeekAsync());
        }, RoutingStrategies.Tunnel, true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            if (_scrubbing) UiEvent.Observe(CommitSeekAsync());
        }, RoutingStrategies.Bubble, true);
        SeekSlider.PointerMoved += (_, args) =>
        {
            if (!SeekSlider.IsEnabled || SeekSlider.Bounds.Width <= 0) return;
            var fraction = Math.Clamp(args.GetPosition(SeekSlider).X / SeekSlider.Bounds.Width, 0, 1);
            ToolTip.SetTip(SeekSlider, FormatTime((long)(fraction * SeekSlider.Maximum)));
        };
    }

    private void OnStatusActionClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(RetryOrCancelPlaybackAsync());

    private async Task RetryOrCancelPlaybackAsync()
    {
        if (IsLoading)
        {
            _failed = false;
            ResetPlayback(false);
            TryLoadPoster();
        }
        else
        {
            await StartPlaybackAsync();
        }
    }

    private void OnPlayClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(ToggleOrCancelPlaybackAsync());

    private async Task ToggleOrCancelPlaybackAsync()
    {
        if (IsAudio && IsLoading)
        {
            _failed = false;
            ResetPlayback(false);
            return;
        }

        await TogglePlaybackAsync();
    }

    private async Task TogglePlaybackAsync()
    {
        if (!IsAccessAllowed || IsLoading) return;
        if (_player is not { } player || player.State.Ended)
        {
            await StartPlaybackAsync();
            return;
        }

        var pause = IsPlaying;
        _pausedIntent = pause;
        _pauseRequested = pause;
        SetFrameInterval(ActiveFrameInterval);
        ShowControls();
        UpdateLabels();
        await RunCommandAsync(() => player.SetPausedAsync(pause));
    }

    private void OnStopClick(object? _, RoutedEventArgs args)
    {
        _failed = false;
        ResetPlayback(false);
        TryLoadPoster();
    }

    private void OnCanvasTapped(object? _, TappedEventArgs args) =>
        UiEvent.Observe(HandleCanvasTapAsync(args));

    private async Task HandleCanvasTapAsync(TappedEventArgs args)
    {
        PlayerSurface.Focus();
        ShowControls();
        args.Handled = true;
        await TogglePlaybackAsync();
    }

    private void OnSeekChanged(object? _, RangeBaseValueChangedEventArgs args)
    {
        if (!_initialized || _updating || !SeekSlider.IsEnabled) return;
        _seeking = true;
        _timer.Start();
        _pendingSeek = (long)args.NewValue;
        _seekDeadline = Environment.TickCount64 + 10000;
        SetFrameInterval(ActiveFrameInterval);
        ++_seekRevision;
        _seekTimer.Stop();
        if (!_scrubbing) _seekTimer.Start();
        ShowControls();
        UpdateLabels();
    }

    private async Task CommitSeekAsync()
    {
        _seekTimer.Stop();
        _scrubbing = false;
        if (_player is not { } player || !SeekSlider.IsEnabled)
        {
            _seeking = false;
            _pendingSeek = null;
            UpdateLabels();
            return;
        }

        var revision = _seekRevision;
        var target = (long)SeekSlider.Value;
        _pendingSeek = target;
        _seekDeadline = Environment.TickCount64 + 3000;
        await RunCommandAsync(() => player.SeekAsync(target));
        // Keep the chosen time until the native snapshot catches up; stale completions cannot reset a newer drag.
        if (revision == _seekRevision && ReferenceEquals(player, _player))
            _seekDeadline = Environment.TickCount64 + 3000;
    }

    private void OnMuteClick(object? _, RoutedEventArgs args)
    {
        ToggleMute();
    }

    private void ToggleMute()
    {
        VolumeSlider.Value = VolumeSlider.Value < 1 ? _lastAudibleVolume : 0;
    }

    private void OnVolumeChanged(object? _, RangeBaseValueChangedEventArgs args) =>
        UiEvent.Observe(ApplyVolumeAsync(args.NewValue));

    private async Task ApplyVolumeAsync(double volume)
    {
        if (!_initialized) return;
        _preferredVolume = (int)volume;
        if (_preferredVolume > 0) _lastAudibleVolume = _preferredVolume;
        UpdateLabels();
        if (_player is { } player) await RunCommandAsync(() => player.SetVolumeAsync(_preferredVolume));
    }

    private void OnFullscreenClick(object? _, RoutedEventArgs args)
    {
        ToggleFullscreen();
    }

    private void ToggleFullscreen()
    {
        if (IsAudio) return;
        if (_fullscreen is not null)
        {
            _fullscreen.Close();
            return;
        }

        if (!IsAccessAllowed || OpenSource is null || Content is not Control content) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        _fullscreenReturnFocus = owner?.FocusManager.GetFocusedElement() as Control;
        Content = null;
        var window = _fullscreen = new FileVideoFullscreenWindow { Title = FileName, Content = content };
        KeyboardNavigation.SetTabNavigation(PlayerSurface, KeyboardNavigationMode.Cycle);
        window.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
            args.Handled = true;
            window.Close();
        }, RoutingStrategies.Tunnel, true);
        window.Closed += (_, _) =>
        {
            Content = content;
            _fullscreen = null;
            _controlsTimer.Stop();
            KeyboardNavigation.SetTabNavigation(PlayerSurface, KeyboardNavigationMode.Continue);
            ShowControls();
            UpdateLabels();
            var focus = _fullscreenReturnFocus;
            _fullscreenReturnFocus = null;
            if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
        };
        window.Opened += (_, _) => PlayerSurface.Focus();
        if (owner is null) window.Show();
        else window.Show(owner);
        _controlsTimer.Start();
        TryLoadPoster();
        ShowControls();
        UpdateLabels();
    }

    private void ShowControls()
    {
        TransportPanel.Opacity = 1;
        TransportPanel.IsHitTestVisible = true;
        _controlsHideAt = Environment.TickCount64 + 2500;
    }

    private void HideIdleControls()
    {
        if (_fullscreen is null)
        {
            _controlsTimer.Stop();
            ShowControls();
            return;
        }

        if (!IsPlaying || IsLoading || _seeking || TransportPanel.IsPointerOver ||
            TransportPanel.IsKeyboardFocusWithin ||
            Environment.TickCount64 < _controlsHideAt) return;
        TransportPanel.Opacity = 0;
        TransportPanel.IsHitTestVisible = false;
    }
}

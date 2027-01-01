using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Views.Overlay;
using Rokat.GameActivity;
using Rokat.GameActivity.Overlay;
using Serilog;

namespace Rokat.Desktop.Services.Overlay;

/// <summary>Joins saved preferences, local game detection and the existing voice model in a non-activating overlay.</summary>
internal sealed class GameOverlayController : IDisposable, IAsyncDisposable
{
    private readonly IRunningGameSource _games;
    private GameOverlaySettingsSnapshot _settings;
    private readonly IGameOverlayPlatform _platform;
    private readonly ILogger _logger;
    private readonly ViewModels.Overlay.GameOverlayViewModel _model = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _observation;
    private Task? _completion;
    private ViewModels.Voice.VoiceViewModel? _voice;
    private GameOverlayWindow? _window;
    private GameOverlayHotkey? _hotkey;
    private GameOverlayShortcut? _visibilityShortcut = ReadVisibilityShortcut();
    private bool _hiddenByShortcut;
    private (GameOverlayTarget Window, RunningGameProcess Process)? _observedTarget;
    private long _foregroundVersion;
    private int _updatePending;
    private bool _trackingEnabled;
    private bool _unavailable;
    private bool _disposed;

    public GameOverlayController(IRunningGameSource games, GameOverlaySettingsSnapshot settings,
        IGameOverlayPlatform platform, ILogger logger)
    {
        _games = games;
        _settings = settings;
        _platform = platform;
        _logger = logger;
        _platform.ForegroundChanged += OnForegroundChanged;
        WeakReferenceMessenger.Default.Register<GameOverlayController, ShortcutBindingsChanged>(this,
            static (controller, _) => controller.UpdateVisibilityShortcut());
        _observation = Task.Run(ObserveForegroundAsync);
    }

    private static GameOverlayShortcut? ReadVisibilityShortcut() =>
        GameOverlayShortcut.TryCreate(ShortcutBindings.GetKeys(ShortcutAction.ToggleGameOverlay), out var shortcut)
            ? shortcut
            : null;

    private void UpdateVisibilityShortcut()
    {
        _visibilityShortcut = ReadVisibilityShortcut();
        RefreshVisibility();
    }

    private void OnForegroundChanged(long version)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _foregroundVersion = Math.Max(_foregroundVersion, version);
            if (_observedTarget is not { } target || target.Window.ForegroundVersion >= _foregroundVersion) return;
            _observedTarget = null;
            HideOverlay();
        }, DispatcherPriority.Input);
    }

    private void ToggleVisibility()
    {
        // A queued hotkey can arrive after the player switches to another window.
        if (_disposed || !CanShowOverlay(_settings) || _observedTarget is not { } observed) return;
        var (target, process) = observed;
        if (!IsAllowedGame(process, _settings) ||
            _platform.GetForegroundTarget() is not { } current ||
            current.WindowHandle != target.WindowHandle || current.ProcessId != target.ProcessId ||
            current.ThreadId != target.ThreadId || current.ForegroundVersion != target.ForegroundVersion) return;

        _hiddenByShortcut = !_hiddenByShortcut;
        RefreshVisibility();
    }

    public void ApplySettings(GameOverlaySettingsSnapshot settings)
    {
        Volatile.Write(ref _settings, settings);
        RefreshVisibility();
    }

    public void SetVoice(ViewModels.Voice.VoiceViewModel? voice)
    {
        if (_voice is not null)
        {
            _voice.CurrentVoiceChanged -= OnCurrentVoiceChanged;
            _voice.PropertyChanged -= OnVoiceChanged;
            _voice.Participants.CollectionChanged -= OnParticipantsChanged;
        }

        _voice = voice;
        if (_voice is not null)
        {
            _voice.CurrentVoiceChanged += OnCurrentVoiceChanged;
            _voice.PropertyChanged += OnVoiceChanged;
            _voice.Participants.CollectionChanged += OnParticipantsChanged;
        }

        RefreshVoice();
    }

    private async Task ObserveForegroundAsync()
    {
        var token = _lifetime.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        (nint Window, uint Thread, long ForegroundVersion, RunningGameProcess Process)? lastChecked = null;
        var publishedTarget = false;
        var confirmed = false;
        try
        {
            do
            {
                // Poll window geometry, but recheck process identity only for a new foreground binding.
                var target = Volatile.Read(ref _trackingEnabled) ? _platform.GetForegroundTarget() : null;
                if (target is null && !Volatile.Read(ref _trackingEnabled)) continue;

                (GameOverlayTarget Window, RunningGameProcess Process)? observed = null;
                if (target is not null && FindTrackedProcess(target.ProcessId) is { } process)
                {
                    var binding = (target.WindowHandle, target.ThreadId, target.ForegroundVersion, process);
                    if (lastChecked != binding)
                    {
                        confirmed = _games.IsCurrentProcess(process);
                        lastChecked = binding;
                    }

                    if (confirmed) observed = (target, process);
                }

                // Publish loss once. While a game is tracked, keep refreshing so the native
                // guard can hide and recover even if the next sample has identical geometry.
                if (observed is null && !publishedTarget) continue;
                if (Interlocked.CompareExchange(ref _updatePending, 1, 0) != 0) continue;
                publishedTarget = observed is not null;
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref _updatePending, 0);
                    if (_disposed) return;
                    if (observed is { } candidate && candidate.Window.ForegroundVersion < _foregroundVersion) return;
                    _observedTarget = observed;
                    RefreshVisibility();
                }, DispatcherPriority.Background);
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _platform.Hide();
            _logger.WriteSafeFailure(exception, "GameOverlayObservation");
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _unavailable = true;
                RefreshVisibility();
            });
        }
    }

    private RunningGameProcess? FindTrackedProcess(int processId)
    {
        var settings = Volatile.Read(ref _settings);
        foreach (var game in _games.RunningGames)
        {
            if (!settings.IsEnabledFor(game.ApplicationId, game.OverlayEnabledByDefault)) continue;
            foreach (var process in game.Processes)
            {
                if (process.ProcessId == processId && process.StartedAt.HasValue) return process;
            }
        }

        return null;
    }

    private void OnCurrentVoiceChanged(object? sender, EventArgs args)
    {
        RefreshVoice();
    }

    private void OnParticipantsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        RefreshVoice();
    }

    private void OnVoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModels.Voice.VoiceViewModel.Deafened) or nameof(ViewModels.Voice.VoiceViewModel.Muted)
            or nameof(ViewModels.Voice.VoiceViewModel.HasVoice) or nameof(ViewModels.Voice.VoiceViewModel.IsAfk)) RefreshVoice();
    }

    private void RefreshVoice()
    {
        if (_disposed) return;
        _model.UpdateParticipants(_voice?.Participants ?? []);
        RefreshVisibility();
    }

    private void RefreshVisibility()
    {
        if (_disposed) return;
        try
        {
            var settings = _settings;
            var eligible = CanShowOverlay(settings);
            Volatile.Write(ref _trackingEnabled, eligible);
            if (!eligible) _observedTarget = null;
            var target = _observedTarget?.Window;
            var process = _observedTarget?.Process;
            if (!eligible || target is null || process is null || !IsAllowedGame(process, settings))
            {
                HideOverlay();
                return;
            }

            var area = target.ClientBounds;
            var scale = target.Scale;
            var preferredOverlayScale = settings.OverlayScale;
            var availableWidth = area.Width / scale;
            var availableHeight = area.Height / scale;
            if (!double.IsFinite(scale) || scale <= 0 || availableWidth / preferredOverlayScale < 80 ||
                availableHeight / preferredOverlayScale < GameOverlayWindow.OverflowRowHeight)
            {
                HideOverlay();
                return;
            }

            if (_hiddenByShortcut)
            {
                _hotkey?.Update(_visibilityShortcut);
                _platform.Hide();
                return;
            }

            var overlayScale = Math.Min(preferredOverlayScale, availableWidth / GameOverlayWindow.MinimumLayoutWidth);
            var capacity = GameOverlayWindow.CalculateVisibleCapacity(availableHeight / overlayScale, _model.ParticipantCount);
            if (capacity == 0)
            {
                HideOverlay();
                return;
            }

            _model.SetVisibleCapacity(capacity);
            var layoutHeight = _model.VisibleParticipants.Count * GameOverlayWindow.ParticipantRowHeight +
                               (_model.HasRemaining ? GameOverlayWindow.OverflowRowHeight : 0);
            _model.BackgroundOpacity = settings.BackgroundOpacityPercent / 100d;
            _model.Opacity = settings.Opacity;
            if (!EnsureWindow(layoutHeight)) return;
            var window = _window!;
            var layoutWidth = window.FitContent(availableWidth / overlayScale, layoutHeight);
            var width = Math.Min(availableWidth, layoutWidth * overlayScale);
            var height = Math.Min(availableHeight, layoutHeight * overlayScale);
            var left = Math.Clamp(settings.OffsetX, 0, availableWidth - width);
            var top = Math.Clamp(
                settings.OffsetY ?? GameOverlaySettingsSnapshot.DefaultTop(availableHeight, height),
                0, availableHeight - height);
            var bounds = new GameOverlayBounds(area.Left + (int)Math.Round(left * scale),
                area.Top + (int)Math.Round(top * scale), Math.Min(area.Width, (int)Math.Round(width * scale)),
                Math.Min(area.Height, (int)Math.Round(height * scale)));
            // Position the hidden HWND first so Avalonia receives the destination monitor's DPI.
            // No persisted offsets are changed when the current game needs a smaller viewport.
            if (!_platform.Present(target, bounds))
            {
                _hotkey?.Update(null);
                return;
            }
            window.Width = width;
            window.Height = height;
            // Avalonia can refresh native styles when showing or resizing the window.
            // Restore input pass-through after those updates, before exposing its content.
            if (!_platform.Present(target, bounds))
            {
                _hotkey?.Update(null);
                return;
            }
            if (window.ActualTransparencyLevel != WindowTransparencyLevel.Transparent)
            {
                window.SetPanelVisible(false);
                HideOverlay();
                return;
            }

            window.SetPanelVisible(true);
            _hotkey?.Update(_visibilityShortcut);
        }
        catch (Exception exception)
        {
            HideOverlay();
            _unavailable = true;
            _logger.WriteSafeFailure(exception, "GameOverlayPresentation");
        }
    }

    private bool CanShowOverlay(GameOverlaySettingsSnapshot settings) =>
        !_unavailable && settings is { Enabled: true, OpacityPercent: > 0 } &&
        _voice is { IsMediaConnected: true, IsAfk: false, Participants.Count: > 0 };

    private bool IsAllowedGame(RunningGameProcess process, GameOverlaySettingsSnapshot settings) =>
        _games.RunningGames.FirstOrDefault(candidate => candidate.Processes.Contains(process)) is { } game &&
        settings.IsEnabledFor(game.ApplicationId, game.OverlayEnabledByDefault);

    private void HideOverlay()
    {
        _hotkey?.Update(null);
        _platform.Hide();
    }

    private bool EnsureWindow(double initialLayoutHeight)
    {
        if (_window is not null) return true;
        _window = new GameOverlayWindow(_model, initialLayoutHeight);
        // Avalonia must start its renderer, but the first frame stays fully invisible.
        // Native input transparency is installed before the first possible visible frame.
        if (_window.TryGetPlatformHandle() is not { Handle: not 0 } handle || !_platform.Attach(handle.Handle))
        {
            _unavailable = true;
            _window.Close();
            _window = null;
            return false;
        }

        _window.Show();
        _platform.Hide();
        if (handle.HandleDescriptor == "HWND")
            _hotkey = new GameOverlayHotkey(_window, handle.Handle, ToggleVisibility, _logger);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        SetVoice(null);
        _disposed = true;
        _platform.ForegroundChanged -= OnForegroundChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _lifetime.Cancel();
        _hotkey?.Dispose();
        _hotkey = null;
        _platform.Hide();
        _window?.Close();
        _window = null;
        _model.Dispose();
        _completion = CompleteStopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_completion is not null) await _completion.ConfigureAwait(false);
    }

    private async Task CompleteStopAsync()
    {
        await _observation.ConfigureAwait(false);
        _platform.Dispose();
        _lifetime.Dispose();
    }
}

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Services.Overlay;
using Rokat.Desktop.Services.Preferences;
using Rokat.Platform.Windows.Overlay;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the optional local overlay independently of published game presence and selected text servers.</summary>
public sealed partial class MainWindowViewModel
{
    private GameOverlayController? _gameOverlay;
    private GameOverlaySettingsSnapshot _appliedOverlaySettings = GameOverlayPreferences.Load().Snapshot();

    [ObservableProperty] public partial Overlay.GameOverlaySettingsViewModel? GameOverlaySettings { get; private set; }

    private void EnsureGameOverlaySettings()
    {
        if (GameOverlaySettings is not null) return;
        var settings = new Overlay.GameOverlaySettingsViewModel(_appliedOverlaySettings);
        settings.UpdateRunningGames(_gameActivity?.RunningGames ?? []);
        settings.Saved += OnOverlaySettingsSaved;
        settings.PropertyChanged += OnGameSettingsChanged;
        GameOverlaySettings = settings;
    }

    private void OnOverlaySettingsSaved(object? sender, EventArgs args)
    {
        if (sender is not Overlay.GameOverlaySettingsViewModel settings) return;
        _appliedOverlaySettings = settings.Applied;
        _gameOverlay?.ApplySettings(_appliedOverlaySettings);
    }

    private void InitializeGameOverlay()
    {
        if (_gameActivity is null) return;
        _gameActivity.RunningGamesChanged += OnOverlayRunningGamesChanged;
        try
        {
            _gameOverlay = new GameOverlayController(_gameActivity, _appliedOverlaySettings,
                new WindowsGameOverlayPlatform(), _logger);
            _gameOverlay.SetVoice(Voice);
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "GameOverlayStart");
        }
    }

    private void OnOverlayRunningGamesChanged(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested || _gameActivity is null) return;
            GameOverlaySettings?.UpdateRunningGames(_gameActivity.RunningGames);
        });
    }

    private void StopGameOverlay()
    {
        if (_gameActivity is not null) _gameActivity.RunningGamesChanged -= OnOverlayRunningGamesChanged;
        if (GameOverlaySettings is { } settings)
        {
            settings.Saved -= OnOverlaySettingsSaved;
            settings.PropertyChanged -= OnGameSettingsChanged;
        }
        _gameOverlay?.Dispose();
    }
}

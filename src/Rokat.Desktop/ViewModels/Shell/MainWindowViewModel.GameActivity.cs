using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Models.Profile;
using Rokat.GameActivity;
using Rokat.GameActivity.Catalog;
using Rokat.Platform.Windows.GameActivity;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Connects the standalone local game detector to saved privacy preferences and authenticated server sessions.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly ManualGameMappings _manualGameMappings = new();
    private GameActivityService? _gameActivity;
    private Task? _gameActivityStart;

    [ObservableProperty] public partial Profile.GameActivitySettingsViewModel? GameActivitySettings { get; private set; }

    private void EnsureGameActivitySettings()
    {
        if (GameActivitySettings is not null) return;
        GameActivitySettings = new Profile.GameActivitySettingsViewModel(_localProfile.Snapshot,
            ReadRunningGameChoicesAsync, ApplyGameSettingsAsync);
        GameActivitySettings.PropertyChanged += OnGameSettingsChanged;
    }

    private async Task ApplyGameSettingsAsync(bool hidden, IReadOnlyList<ManualGameMappingSnapshot> mappings,
        CancellationToken cancellationToken)
    {
        await _localProfile.SaveGameSettingsAsync(hidden, mappings, cancellationToken);
        UpdateManualGameMappings();
        await PublishCurrentGameAsync();
    }

    private void InitializeGameActivity()
    {
        _gameActivity = new GameActivityService(new WindowsGameProcessScanner(), _manualGameMappings);
        _gameActivity.ProcessScanFailed += OnGameProcessScanFailed;
        UpdateManualGameMappings();
        _gameActivity.CurrentActivityChanged += OnLocalGameChanged;
        InitializeGameOverlay();
        _gameActivityStart = StartGameActivityAsync();
    }

    private Task<IReadOnlyList<ManualGameProcess>> ReadRunningGameChoicesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var processes = _gameActivity?.RunningProcesses.ToArray() ?? [];
        return Task.Run<IReadOnlyList<ManualGameProcess>>(() => processes
            .GroupBy(process => process.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                token.ThrowIfCancellationRequested();
                return new ManualGameProcess(group.Key, group.Key,
                    group.Any(process => HasMainWindow(process.ProcessId)));
            }).ToArray(), token);
    }

    private static bool HasMainWindow(int processId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.MainWindowHandle != IntPtr.Zero;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Processes may exit or deny access while the list is being read.
            return false;
        }
    }

    private async Task StartGameActivityAsync()
    {
        var token = _lifetime.Token;
        var activity = _gameActivity!;
        try
        {
            await Task.Run(() => activity.StartAsync(token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "GameActivityStart");
        }
    }

    private void UpdateManualGameMappings()
    {
        _gameActivity?.UpdateManualGames(
            (_localProfile.Snapshot.ManualGames ?? [])
            .Select(game => new ManualGameMapping("user:" + game.ExecutableName.ToLowerInvariant(), game.Name,
                [game.ExecutableName], game.LaunchUri)));
    }

    private void OnGameProcessScanFailed(Exception error)
    {
        _logger.WriteSafeFailure(error, "GameActivity.ProcessScan");
    }

    private void OnLocalGameChanged(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested) return;
            _ = PublishCurrentGameAsync();
        });
    }

    private GameActivityDto? CurrentPublishedGame(TextContextKey key) =>
        _selectedPresences.TryGetValue(key, out var presence) && presence != PresenceStatus.Invisible &&
        !_localProfile.Snapshot.HideGameActivity && _gameActivity?.CurrentActivity is { } game
        ? new GameActivityDto(game.ApplicationId, game.Name, game.StartedAt, game.Details, game.State)
        : null;

    private Task PublishCurrentGameAsync() =>
        Task.WhenAll(_chats.Values.ToArray().Select(PublishGameAsync));

    private async Task PublishGameAsync(Chat.TextChatViewModel chat)
    {
        try
        {
            await chat.SetGameActivityAsync(CurrentPublishedGame(chat.ContextKey), _lifetime.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "GameActivityPublish");
        }
    }

    private void OnChatGameActivityChanged(Chat.TextChatViewModel chat, GameActivityChanged notice)
    {
        if (CardSession.MatchesChat(chat)) CardSession.ApplyGameNotice(notice);
    }

    private async Task StopGameActivityAsync()
    {
        if (_gameActivity is not { } activity) return;
        activity.CurrentActivityChanged -= OnLocalGameChanged;
        activity.ProcessScanFailed -= OnGameProcessScanFailed;
        if (_gameActivityStart is not null) await _gameActivityStart.ConfigureAwait(false);
        await activity.DisposeAsync().ConfigureAwait(false);
    }
}
